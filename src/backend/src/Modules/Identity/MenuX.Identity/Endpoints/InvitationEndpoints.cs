using System.Globalization;
using System.Net.Mail;
using MenuX.Audit.Contracts;
using MenuX.Identity.Application;
using MenuX.Identity.Contracts;
using MenuX.Identity.Infrastructure;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Tenancy;
using MenuX.Infrastructure.Web;
using MenuX.Tenancy.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Identity.Endpoints;

/// <summary>
/// A waiting invitation. <see cref="Status"/>: <c>waiting</c> or <c>expired</c>. <see cref="Email"/> delivery:
/// <c>sending</c>, <c>sent</c> (the mail server accepted it) or <c>failed</c> (not sent after five minutes).
/// </summary>
public sealed record InvitationResponse(
    Guid Id, string Email, string RoleKey, IReadOnlyList<Guid> LocationIds, string Status, string EmailStatus,
    DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt, string? InvitedBy);

/// <summary>An empty <see cref="LocationIds"/> means every location of the business.</summary>
public sealed record InviteRequest(string? Email, string? RoleKey, IReadOnlyList<Guid>? LocationIds);

/// <summary>The secret code from the invitation link; in the body so it never appears in an address or a server log.</summary>
public sealed record InvitationTokenRequest(string? Token)
{
    public override string ToString() => nameof(InvitationTokenRequest);
}

/// <summary>What the invited person sees. No <see cref="Locations"/> = the whole business.</summary>
public sealed record InvitationDetailsResponse(
    Guid TenantId, string BusinessName, string RoleKey, string? InvitedBy, IReadOnlyList<string> Locations, bool AlreadyAccepted);

/// <summary>An invitation the signed-in person can accept. No <see cref="Locations"/> = the whole business.</summary>
public sealed record MyInvitationResponse(Guid Id, string BusinessName, string RoleKey, string? InvitedBy, IReadOnlyList<string> Locations);

/// <summary>Staff invitations by email (slice 8e-1; D8-8).</summary>
internal static class InvitationEndpoints
{
    private const string SelectSql = """
        SELECT i.id, i.email::text, r.key, i.location_ids, i.expires_at <= now(), i.sent_at IS NOT NULL,
               i.requested_at < now() - interval '5 minutes', i.requested_at, i.expires_at, u.display_name
        FROM identity.invitations i
        JOIN identity.roles r ON r.id = i.role_id
        LEFT JOIN identity.users u ON u.id = i.invited_by
        WHERE i.tenant_id = @t AND i.status = 'pending' AND (@i::uuid IS NULL OR i.id = @i)
        ORDER BY i.created_at DESC, i.id
        """;

    public static void MapInvitationEndpoints(this IEndpointRouteBuilder identity)
    {
        identity.MapGet("/invitations", ListAsync).RequirePermission(Permissions.MemberManage)
            .WithName("ListInvitations").WithSummary("Invitations that wait for an answer, newest first")
            .Produces<List<InvitationResponse>>();
        identity.MapPost("/invitations", InviteAsync).RequirePermission(Permissions.MemberManage)
            .WithName("InviteMember").WithSummary("Invite someone by email (only an Owner can invite an Owner)")
            .Produces<InvitationResponse>(StatusCodes.Status201Created).ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status429TooManyRequests);
        identity.MapPost("/invitations/{invitationId:guid}/resend", ResendAsync).RequirePermission(Permissions.MemberManage)
            .WithName("ResendInvitation").WithSummary("Send the invitation again with a new link; the old link stops working")
            .Produces<InvitationResponse>().ProducesProblem(StatusCodes.Status429TooManyRequests);
        identity.MapDelete("/invitations/{invitationId:guid}", CancelAsync).RequirePermission(Permissions.MemberManage)
            .WithName("CancelInvitation").WithSummary("Cancel a waiting invitation; its link stops working")
            .Produces(StatusCodes.Status204NoContent);

        identity.MapPost("/invitations/view", ViewAsync)
            .WithName("ViewInvitation").WithSummary("The invitation of a link, for the signed-in person it was sent to (no business selected)")
            .Produces<InvitationDetailsResponse>().ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status410Gone);
        identity.MapPost("/invitations/accept", AcceptAsync)
            .WithName("AcceptInvitation").WithSummary("Accept the invitation of a link: the signed-in person joins the business (no business selected)")
            .Produces<InvitationDetailsResponse>().ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status410Gone);
    }

    /// <summary>The signed-in person's own invitations, without a link: found by their verified email (no business selected).</summary>
    public static void MapMyInvitationEndpoints(this IEndpointRouteBuilder identity)
    {
        identity.MapGet("/me/invitations", ListMineAsync)
            .WithName("ListMyInvitations").WithSummary("Invitations waiting for the signed-in person's answer (no business selected)")
            .Produces<List<MyInvitationResponse>>();
        identity.MapPost("/me/invitations/{invitationId:guid}/accept", AcceptMineAsync)
            .WithName("AcceptMyInvitation").WithSummary("Accept one of the signed-in person's own invitations (no business selected)")
            .Produces<InvitationDetailsResponse>().ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status410Gone);
    }

    private static async Task<IResult> ListMineAsync(ITenantContext tenant, InvitationAcceptance invitations, HttpContext http, CancellationToken ct)
    {
        if (RefuseForPerson(tenant) is { } refusal)
        {
            return refusal;
        }

        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok((await invitations.ListAsync(tenant.UserId!.Value, ct))
            .Select(v => new MyInvitationResponse(v.InvitationId, v.BusinessName, v.RoleKey, v.InvitedBy, v.Locations)).ToList());
    }

    private static async Task<IResult> AcceptMineAsync(
        Guid invitationId, ITenantContext tenant, InvitationAcceptance invitations, IMembershipCache cache, HttpContext http, CancellationToken ct) =>
        Joined(await AnswerAsync(tenant, userId => invitations.AcceptOwnAsync(userId, invitationId, ct), http), tenant, cache);

    private static async Task<IResult> ListAsync(ITenantContext tenant, PostgresUnitOfWork uow, CancellationToken ct) =>
        Results.Ok(await ReadAsync(uow, tenant.TenantId!.Value, null, ct));

    private static async Task<IResult> InviteAsync(
        InviteRequest request, ITenantContext tenant, PostgresUnitOfWork uow, ITenancyApi tenancy, IAuditLog audit,
        IOptions<InvitationOptions> options, CancellationToken ct)
    {
        var tenantId = tenant.TenantId!.Value;
        if (await MemberAccess.LockAndAuthorizeAsync(uow, tenantId, tenant.UserId!.Value, ct) is not { } inviter)
        {
            return NoLongerAllowed();
        }

        var (connection, transaction) = uow.GetOrStart();
        var locations = (request.LocationIds ?? []).Distinct().ToArray();
        var role = string.IsNullOrWhiteSpace(request.RoleKey)
            ? null
            : await MemberAccess.FindSystemRoleAsync(connection, transaction, request.RoleKey.Trim(), null, ct);
        if (role is not null && !inviter.MayGive(role, locations))
        {
            return Forbidden(role);
        }

        var email = request.Email?.Trim() ?? string.Empty;
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!IsEmail(email))
        {
            errors["email"] = ["Enter a valid email address."];
        }

        if (role is null)
        {
            errors["roleKey"] = ["Choose a role."];
        }
        else if (role.Key == Roles.Owner && locations.Length > 0)
        {
            errors["locationIds"] = ["An owner always has all locations."];
        }
        else if (!await tenancy.LocationsBelongToTenantAsync(locations, ct))
        {
            errors["locationIds"] = ["Unknown location."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (await FindConflictAsync(connection, transaction, tenantId, email, options.Value.PerBusinessPerDay, ct) is { } conflict)
        {
            return conflict;
        }

        var id = Guid.CreateVersion7();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO identity.invitations (tenant_id, id, email, role_id, location_ids, expires_at, invited_by)
            VALUES (@t, @i, @email, @role, @locations, now() + @lifetime, @by)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("t", tenantId);
            insert.Parameters.AddWithValue("i", id);
            insert.Parameters.AddWithValue("email", email);
            insert.Parameters.AddWithValue("role", role!.Id);
            insert.Parameters.AddWithValue("locations", locations);
            insert.Parameters.AddWithValue("lifetime", options.Value.Lifetime);
            insert.Parameters.AddWithValue("by", tenant.UserId!.Value);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await RequestEmailAsync(connection, transaction, tenantId, id, sendNumber: 1, ct);
        await RecordAsync(audit, "invitation.created", id, role.Key, ct);
        return Results.Created("/api/invitations", (await ReadAsync(uow, tenantId, id, ct))[0]);
    }

    private static async Task<IResult> ResendAsync(
        Guid invitationId, ITenantContext tenant, PostgresUnitOfWork uow, IAuditLog audit, IOptions<InvitationOptions> options,
        HttpContext http, CancellationToken ct)
    {
        var (refusal, role) = await AuthorizeChangeAsync(uow, tenant, invitationId, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        var tenantId = tenant.TenantId!.Value;
        var (connection, transaction) = uow.GetOrStart();
        int sendNumber;
        await using (var update = new NpgsqlCommand("""
            UPDATE identity.invitations
            SET send_number = send_number + 1, token_hash = NULL, sent_at = NULL, requested_at = now(), expires_at = now() + @lifetime,
                invited_by = @by, updated_at = now()
            WHERE tenant_id = @t AND id = @i AND status = 'pending' AND requested_at <= now() - @wait
            RETURNING send_number
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("t", tenantId);
            update.Parameters.AddWithValue("i", invitationId);
            update.Parameters.AddWithValue("by", tenant.UserId!.Value);
            update.Parameters.AddWithValue("lifetime", options.Value.Lifetime);
            update.Parameters.AddWithValue("wait", options.Value.ResendAfter);
            if (await update.ExecuteScalarAsync(ct) is not int next)
            {
                http.Response.Headers.RetryAfter = ((int)options.Value.ResendAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return Problem(StatusCodes.Status429TooManyRequests, "invitation_too_soon", "An email was just sent. Wait a minute, then try again.");
            }

            sendNumber = next;
        }

        await RequestEmailAsync(connection, transaction, tenantId, invitationId, sendNumber, ct);
        await RecordAsync(audit, "invitation.resent", invitationId, role!, ct);
        return Results.Ok((await ReadAsync(uow, tenantId, invitationId, ct))[0]);
    }

    private static async Task<IResult> CancelAsync(
        Guid invitationId, ITenantContext tenant, PostgresUnitOfWork uow, IAuditLog audit, CancellationToken ct)
    {
        var (refusal, role) = await AuthorizeChangeAsync(uow, tenant, invitationId, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        var (connection, transaction) = uow.GetOrStart();
        await using (var update = new NpgsqlCommand("""
            UPDATE identity.invitations SET status = 'cancelled', token_hash = NULL, updated_at = now()
            WHERE tenant_id = @t AND id = @i AND status = 'pending'
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("t", tenant.TenantId!.Value);
            update.Parameters.AddWithValue("i", invitationId);
            await update.ExecuteNonQueryAsync(ct);
        }

        await RecordAsync(audit, "invitation.cancelled", invitationId, role!, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ViewAsync(
        InvitationTokenRequest request, ITenantContext tenant, InvitationAcceptance invitations, HttpContext http, CancellationToken ct) =>
        await AnswerAsync(tenant, userId => invitations.ViewAsync(userId, request.Token, ct), http);

    private static async Task<IResult> AcceptAsync(
        InvitationTokenRequest request, ITenantContext tenant, InvitationAcceptance invitations, IMembershipCache cache, HttpContext http, CancellationToken ct) =>
        Joined(await AnswerAsync(tenant, userId => invitations.AcceptAsync(userId, request.Token, ct), http), tenant, cache);

    private static IResult Joined(IResult result, ITenantContext tenant, IMembershipCache cache)
    {
        if (result is IValueHttpResult { Value: InvitationDetailsResponse joined })
        {
            cache.Forget(tenant.UserId!.Value, joined.TenantId); // already committed: the new member can go in at once
        }

        return result;
    }

    private static IResult? RefuseForPerson(ITenantContext tenant) =>
        tenant.UserId is null ? Results.Unauthorized()
        : tenant.TenantId is not null ? Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Don't send X-Tenant-Id for your own invitations.")
        : null;

    private static async Task<IResult> AnswerAsync(
        ITenantContext tenant, Func<Guid, Task<(InvitationOutcome Outcome, InvitationView? View)>> run, HttpContext http)
    {
        if (RefuseForPerson(tenant) is { } refusal)
        {
            return refusal;
        }

        http.Response.Headers.CacheControl = "no-store";
        var (outcome, view) = await run(tenant.UserId!.Value);
        return outcome switch
        {
            InvitationOutcome.Ok or InvitationOutcome.AlreadyAccepted => Results.Ok(new InvitationDetailsResponse(
                view!.TenantId, view.BusinessName, view.RoleKey, view.InvitedBy, view.Locations, outcome == InvitationOutcome.AlreadyAccepted)),
            InvitationOutcome.OtherPerson => Problem(StatusCodes.Status403Forbidden, "invitation_other_person", "This invitation was sent to another email address."),
            InvitationOutcome.Expired => Problem(StatusCodes.Status410Gone, "invitation_expired", "This invitation has expired. Ask for a new one."),
            InvitationOutcome.BusinessUnavailable => Problem(StatusCodes.Status409Conflict, "business_unavailable", "This business isn't available right now."),
            InvitationOutcome.AlreadyMember => Problem(StatusCodes.Status409Conflict, "already_member", "You already belong to this business."),
            _ => Problem(StatusCodes.Status404NotFound, "invitation_not_valid", "This invitation no longer works. Ask for a new one."),
        };
    }

    /// <summary>Takes the member lock; 404 for an invitation that isn't waiting, 403 for one the caller couldn't have given.</summary>
    private static async Task<(IResult? Refusal, string? RoleKey)> AuthorizeChangeAsync(
        PostgresUnitOfWork uow, ITenantContext tenant, Guid invitationId, CancellationToken ct)
    {
        var tenantId = tenant.TenantId!.Value;
        if (await MemberAccess.LockAndAuthorizeAsync(uow, tenantId, tenant.UserId!.Value, ct) is not { } caller)
        {
            return (NoLongerAllowed(), null);
        }

        if ((await ReadAsync(uow, tenantId, invitationId, ct)).FirstOrDefault() is not { } invitation)
        {
            return (Results.NotFound(), null);
        }

        var (connection, transaction) = uow.GetOrStart();
        var role = await MemberAccess.FindSystemRoleAsync(connection, transaction, invitation.RoleKey, null, ct);
        return role is not null && caller.MayGive(role, invitation.LocationIds)
            ? (null, invitation.RoleKey)
            : (Forbidden(role), null);
    }

    private static async Task<IResult?> FindConflictAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, string email, int perDay, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM identity.memberships m JOIN identity.users u ON u.id = m.user_id
                           WHERE m.tenant_id = @t AND m.status = 'active' AND u.email = @email::citext),
                   EXISTS (SELECT 1 FROM identity.invitations WHERE tenant_id = @t AND status = 'pending' AND email = @email::citext),
                   (SELECT count(*) FROM identity.invitations WHERE tenant_id = @t AND created_at > now() - interval '24 hours')
            """, connection, transaction);
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("email", email);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetInt64(2) >= perDay) switch
        {
            (true, _, _) => Problem(StatusCodes.Status409Conflict, "already_member", "This person already belongs to the business."),
            (_, true, _) => Problem(StatusCodes.Status409Conflict, "already_invited", "This person already has an invitation. Send it again or cancel it."),
            (_, _, true) => Problem(StatusCodes.Status429TooManyRequests, "invitation_limit", $"A business can send {perDay} invitations a day. Try again tomorrow."),
            _ => null,
        };
    }

    private static async Task<List<InvitationResponse>> ReadAsync(PostgresUnitOfWork uow, Guid tenantId, Guid? invitationId, CancellationToken ct)
    {
        var (connection, transaction) = uow.GetOrStart();
        await using var command = new NpgsqlCommand(SelectSql, connection, transaction);
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.Add(new NpgsqlParameter("i", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)invitationId ?? DBNull.Value });
        var invitations = new List<InvitationResponse>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            invitations.Add(new InvitationResponse(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<Guid[]>(3),
                reader.GetBoolean(4) ? "expired" : "waiting",
                reader.GetBoolean(5) ? "sent" : reader.GetBoolean(6) ? "failed" : "sending",
                reader.GetFieldValue<DateTimeOffset>(7), reader.GetFieldValue<DateTimeOffset>(8), reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return invitations;
    }

    private static Task<Guid> RequestEmailAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, Guid invitationId, int sendNumber, CancellationToken ct) =>
        OutboxWriter.WriteAsync(connection, transaction, IdentityMigrations.Schema, new OutboundMessage(
            QueueNames.Notifications, SendInvitationHandler.MessageType, tenantId, new SendInvitationTask(invitationId, sendNumber)), ct);

    private static Task RecordAsync(IAuditLog audit, string action, Guid invitationId, string roleKey, CancellationToken ct) =>
        audit.RecordAsync(new AuditEntry(action, "invitation", invitationId.ToString(), new Dictionary<string, string?> { ["role"] = roleKey }), ct);

    private static bool IsEmail(string value) =>
        value.Length is > 0 and <= 254
        && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
        && MailAddress.TryCreate(value, out var address) && address.Address == value
        && address.Host.Contains('.', StringComparison.Ordinal);

    private static IResult Forbidden(InvitedRole? role) => role?.Key == Roles.Owner
        ? Problem(StatusCodes.Status403Forbidden, "owner_only", "Only an owner can invite another owner.")
        : Problem(StatusCodes.Status403Forbidden, "outside_your_rights", "You can only invite people for your own locations and with rights you have.");

    internal static IResult NoLongerAllowed() => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "You can no longer manage the staff of this business.");

    internal static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
