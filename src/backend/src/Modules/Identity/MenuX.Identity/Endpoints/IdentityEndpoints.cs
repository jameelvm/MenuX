using MenuX.Audit.Contracts;
using MenuX.Identity.Application;
using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Tenancy;
using MenuX.Infrastructure.Web;
using MenuX.Tenancy.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Npgsql;

namespace MenuX.Identity.Endpoints;

/// <summary>Identity endpoints: the signed-in user's profile, tenant members and their roles.</summary>
public static class IdentityEndpoints
{
    public static IEndpointRouteBuilder MapIdentityEndpoints(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var identity = api.MapGroup(string.Empty).WithTags("Identity");
        identity.MapGet("/me", GetMeAsync)
            .WithName("GetMe").WithSummary("The signed-in user's profile")
            .Produces<MeResponse>();
        identity.MapGet("/tenant/access", GetAccessAsync).RequireTenant()
            .WithName("GetMyAccess").WithSummary("The signed-in member's own roles, permissions and locations in the selected tenant")
            .Produces<AccessResponse>();
        identity.MapGet("/roles", ListRolesAsync).RequirePermission(Permissions.MemberManage)
            .WithName("ListRoles").WithSummary("System roles and the selected tenant's custom roles")
            .Produces<List<RoleResponse>>();
        identity.MapGet("/members", ListMembersAsync).RequirePermission(Permissions.MemberManage)
            .WithName("ListMembers").WithSummary("Members of the selected tenant with their roles")
            .Produces<List<MemberResponse>>();
        identity.MapPut("/members/{membershipId:guid}/roles", ReplaceRolesAsync).RequirePermission(Permissions.MemberManage)
            .WithName("ReplaceMemberRoles").WithSummary("Replace a member's roles (only an Owner can grant or remove Owner)")
            .Produces<ReplaceRolesResponse>().ProducesProblem(StatusCodes.Status409Conflict);
        identity.MapDelete("/members/{membershipId:guid}", RemoveAsync).RequirePermission(Permissions.MemberManage)
            .WithName("RemoveMember").WithSummary("Remove a member's access (only an Owner can remove an Owner; the last Owner stays)")
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status409Conflict);
        identity.MapInvitationEndpoints();
        identity.MapMyInvitationEndpoints();
        identity.MapGet("/platform/access", () => Results.NoContent()).RequireSuperAdmin()
            .WithName("CheckSuperAdminAccess").WithSummary("204 for a Super Admin, 404 for everybody else")
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status404NotFound);
        return api;
    }

    /// <summary><see cref="SuperAdmin"/> is only for display; every Super Admin endpoint checks again.</summary>
    public sealed record MeResponse(Guid Id, string Email, string DisplayName, bool SuperAdmin);

    /// <summary>What the screens show or hide; every endpoint checks again. No <see cref="Locations"/> = the whole business.</summary>
    public sealed record AccessResponse(IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions, IReadOnlyList<AccessLocation> Locations);

    public sealed record AccessLocation(Guid Id, string Name);

    public sealed record MemberResponse(Guid MembershipId, string Status, Guid UserId, string Email, string DisplayName, IReadOnlyList<string> Roles,
        IReadOnlyList<Guid> LocationIds);

    public sealed record RoleResponse(string Key, string Name, bool IsSystem);

    public sealed record ReplaceRolesRequest(IReadOnlyList<string>? RoleKeys);

    public sealed record ReplaceRolesResponse(IReadOnlyList<string> Roles);

    private static async Task<IResult> GetMeAsync(ITenantContext tenant, PostgresUnitOfWork uow, CancellationToken ct)
    {
        var (connection, transaction) = uow.GetOrStart();
        await using var command = new NpgsqlCommand("SELECT id, email, display_name, identity.is_platform_admin() FROM identity.users WHERE id = @u", connection, transaction);
        command.Parameters.AddWithValue("u", tenant.UserId ?? Guid.Empty);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? Results.Ok(new MeResponse(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)))
            : Results.NotFound();
    }

    private static async Task<IResult> ListRolesAsync(PostgresUnitOfWork uow, CancellationToken ct)
    {
        var (connection, transaction) = uow.GetOrStart();
        await using var command = new NpgsqlCommand(
            "SELECT key, name, tenant_id IS NULL FROM identity.roles ORDER BY tenant_id NULLS FIRST, key", connection, transaction);
        var roles = new List<RoleResponse>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            roles.Add(new RoleResponse(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
        }

        return Results.Ok(roles);
    }

    /// <summary>Read from the database, not the 60 s cache: right after a role change the screens must show the new one.</summary>
    private static async Task<IResult> GetAccessAsync(ITenantContext tenant, PostgresUnitOfWork uow, ITenancyApi tenancy, CancellationToken ct)
    {
        var tenantId = tenant.TenantId!.Value;
        var (connection, transaction) = uow.GetOrStart();
        if (await MemberAccess.FindAsync(connection, transaction, tenantId, tenant.UserId!.Value, ct) is not { } access
            || await FindMemberAsync(connection, transaction, tenantId, access.MembershipId, ct) is not { } member)
        {
            return Results.NotFound();
        }

        IReadOnlyList<AccessLocation> locations = member.LocationIds.Count == 0
            ? []
            : [.. (await tenancy.ListPublicLocationStatesAsync(tenantId, ct)).Where(l => member.LocationIds.Contains(l.LocationId))
                .Select(l => new AccessLocation(l.LocationId, l.State.LocationName ?? string.Empty))];
        return Results.Ok(new AccessResponse([.. member.Roles.Order()], [.. access.Permissions.Order()], locations));
    }

    private static async Task<IResult> ListMembersAsync(ITenantContext tenant, PostgresUnitOfWork uow, CancellationToken ct)
    {
        var (connection, transaction) = uow.GetOrStart();
        await using var command = new NpgsqlCommand("""
            SELECT m.id, m.status, u.id, u.email, u.display_name,
                   coalesce(array_agg(r.key ORDER BY r.key) FILTER (WHERE r.key IS NOT NULL), '{}'),
                   array(SELECT ml.location_id FROM identity.membership_locations ml
                         WHERE ml.tenant_id = m.tenant_id AND ml.membership_id = m.id ORDER BY ml.location_id)
            FROM identity.memberships m
            JOIN identity.users u ON u.id = m.user_id
            LEFT JOIN identity.membership_roles mr ON mr.tenant_id = m.tenant_id AND mr.membership_id = m.id
            LEFT JOIN identity.roles r ON r.id = mr.role_id
            WHERE m.tenant_id = @t AND m.status <> 'disabled'
            GROUP BY m.tenant_id, m.id, m.status, u.id, u.email, u.display_name
            ORDER BY u.display_name
            """, connection, transaction);
        command.Parameters.AddWithValue("t", tenant.TenantId!.Value);
        var members = new List<MemberResponse>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            members.Add(new MemberResponse(
                reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4),
                reader.GetFieldValue<string[]>(5), reader.GetFieldValue<Guid[]>(6)));
        }

        return Results.Ok(members);
    }

    /// <summary>
    /// Replaces a member's roles. Rules [D]: at least one role; only callers with the owner-only
    /// <c>tenant.delete</c> permission can grant or remove the Owner role (no self-promotion by admins);
    /// the tenant must keep at least one active owner (doc 08 invariant). Violations roll back.
    /// </summary>
    private static async Task<IResult> ReplaceRolesAsync(
        Guid membershipId, ReplaceRolesRequest request, ITenantContext tenant, PostgresUnitOfWork uow, IAuditLog audit, IMembershipCache cache,
        HttpContext http, CancellationToken ct)
    {
        var requested = (request.RoleKeys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (requested.Count == 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A member needs at least one role.");
        }

        var tenantId = tenant.TenantId!.Value;
        var (connection, transaction) = uow.GetOrStart();

        if (await MemberAccess.LockAndAuthorizeAsync(uow, tenantId, tenant.UserId!.Value, ct) is not { } caller)
        {
            return InvitationEndpoints.NoLongerAllowed();
        }

        if (await FindMemberAsync(connection, transaction, tenantId, membershipId, ct) is not { } member)
        {
            return Results.NotFound();
        }

        if (!caller.Covers(member.LocationIds))
        {
            return OutsideLocations();
        }

        var current = member.Roles;
        var roleIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        await using (var rolesCommand = new NpgsqlCommand("SELECT key, id FROM identity.roles WHERE key = ANY(@keys)", connection, transaction))
        {
            rolesCommand.Parameters.AddWithValue("keys", requested.ToArray());
            await using var reader = await rolesCommand.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                roleIds[reader.GetString(0)] = reader.GetGuid(1);
            }
        }

        var unknown = requested.Where(k => !roleIds.ContainsKey(k)).ToList();
        if (unknown.Count > 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: $"Unknown role(s): {string.Join(", ", unknown)}.");
        }

        var ownerChanges = current.Contains(Roles.Owner) != requested.Contains(Roles.Owner);
        if (ownerChanges && !caller.Permissions.Contains(Permissions.TenantDelete))
        {
            return InvitationEndpoints.Problem(StatusCodes.Status403Forbidden, "owner_only", "Only an owner can grant or remove the Owner role.");
        }

        // D8-8: nobody gives more than they have, and an owner always has every location.
        var becomesOwner = ownerChanges && requested.Contains(Roles.Owner);
        if ((becomesOwner && !caller.Covers([])) || !await HasAllPermissionsOfAsync(connection, transaction, caller, [.. requested.Select(k => roleIds[k])], ct))
        {
            return InvitationEndpoints.Problem(StatusCodes.Status403Forbidden, "outside_your_rights", "You can only give rights you have yourself.");
        }

        await using (var replace = new NpgsqlCommand("""
            DELETE FROM identity.membership_roles WHERE tenant_id = @t AND membership_id = @m;
            INSERT INTO identity.membership_roles (tenant_id, membership_id, role_id) SELECT @t, @m, unnest(@roles);
            DELETE FROM identity.membership_locations WHERE tenant_id = @t AND membership_id = @m AND @everywhere;
            """, connection, transaction))
        {
            replace.Parameters.AddWithValue("t", tenantId);
            replace.Parameters.AddWithValue("m", membershipId);
            replace.Parameters.AddWithValue("everywhere", becomesOwner);
            replace.Parameters.AddWithValue("roles", requested.Select(k => roleIds[k]).ToArray());
            await replace.ExecuteNonQueryAsync(ct);
        }

        if (!await MemberAccess.HasOwnerAsync(connection, transaction, tenantId, ct))
        {
            return LastOwner();
        }

        await audit.RecordAsync(new AuditEntry("member.roles_changed", "membership", membershipId.ToString(),
            new Dictionary<string, string?> { ["before"] = string.Join(',', current.Order()), ["after"] = string.Join(',', requested.Order()) }), ct);

        ForgetAfterCommit(http, cache, member.UserId, tenantId);
        return Results.Ok(new ReplaceRolesResponse([.. requested.Order()]));
    }

    /// <summary>
    /// Removes a member's access (D8-8). The membership stays as <c>disabled</c>, without roles and locations, so a later
    /// invitation can bring the person back. The member lock makes two removals wait for each other: the last owner stays.
    /// </summary>
    private static async Task<IResult> RemoveAsync(
        Guid membershipId, ITenantContext tenant, PostgresUnitOfWork uow, IAuditLog audit, IMembershipCache cache, HttpContext http, CancellationToken ct)
    {
        var tenantId = tenant.TenantId!.Value;
        if (await MemberAccess.LockAndAuthorizeAsync(uow, tenantId, tenant.UserId!.Value, ct) is not { } caller)
        {
            return InvitationEndpoints.NoLongerAllowed();
        }

        var (connection, transaction) = uow.GetOrStart();
        if (await FindMemberAsync(connection, transaction, tenantId, membershipId, ct) is not { } member)
        {
            return Results.NotFound();
        }

        if (member.Roles.Contains(Roles.Owner) && !caller.Permissions.Contains(Permissions.TenantDelete))
        {
            return InvitationEndpoints.Problem(StatusCodes.Status403Forbidden, "owner_only", "Only an owner can remove an owner.");
        }

        if (!caller.Covers(member.LocationIds))
        {
            return OutsideLocations();
        }

        await using (var remove = new NpgsqlCommand("""
            UPDATE identity.memberships SET status = 'disabled', updated_at = now() WHERE tenant_id = @t AND id = @m;
            DELETE FROM identity.membership_roles WHERE tenant_id = @t AND membership_id = @m;
            DELETE FROM identity.membership_locations WHERE tenant_id = @t AND membership_id = @m;
            """, connection, transaction))
        {
            remove.Parameters.AddWithValue("t", tenantId);
            remove.Parameters.AddWithValue("m", membershipId);
            await remove.ExecuteNonQueryAsync(ct);
        }

        if (!await MemberAccess.HasOwnerAsync(connection, transaction, tenantId, ct))
        {
            return LastOwner(); // not committed: nothing was removed
        }

        await audit.RecordAsync(new AuditEntry("member.removed", "membership", membershipId.ToString(),
            new Dictionary<string, string?> { ["roles"] = string.Join(',', member.Roles.Order()), ["userId"] = member.UserId.ToString() }), ct);
        ForgetAfterCommit(http, cache, member.UserId, tenantId);
        return Results.NoContent();
    }

    private static async Task<bool> HasAllPermissionsOfAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ResolvedMembership caller, Guid[] roleIds, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT NOT EXISTS (SELECT 1 FROM identity.role_permissions WHERE role_id = ANY(@roles) AND permission_key <> ALL(@own))", connection, transaction);
        command.Parameters.AddWithValue("roles", roleIds);
        command.Parameters.AddWithValue("own", caller.Permissions.ToArray());
        return await command.ExecuteScalarAsync(ct) is true;
    }

    /// <summary>A member who still has access, or null.</summary>
    private static async Task<Member?> FindMemberAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, Guid membershipId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT m.user_id,
                   array(SELECT r.key FROM identity.membership_roles mr JOIN identity.roles r ON r.id = mr.role_id
                         WHERE mr.tenant_id = m.tenant_id AND mr.membership_id = m.id),
                   array(SELECT ml.location_id FROM identity.membership_locations ml WHERE ml.tenant_id = m.tenant_id AND ml.membership_id = m.id)
            FROM identity.memberships m WHERE m.tenant_id = @t AND m.id = @m AND m.status <> 'disabled'
            """, connection, transaction);
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("m", membershipId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new Member(reader.GetGuid(0), reader.GetFieldValue<string[]>(1), reader.GetFieldValue<Guid[]>(2))
            : null;
    }

    private sealed record Member(Guid UserId, IReadOnlyList<string> Roles, IReadOnlyList<Guid> LocationIds);

    /// <summary>The response starts after the commit; forgetting earlier could cache the old access again.</summary>
    private static void ForgetAfterCommit(HttpContext http, IMembershipCache cache, Guid userId, Guid tenantId) =>
        http.Response.OnStarting(() =>
        {
            cache.Forget(userId, tenantId);
            return Task.CompletedTask;
        });

    private static IResult LastOwner() =>
        InvitationEndpoints.Problem(StatusCodes.Status409Conflict, "last_owner", "The business must keep at least one owner.");

    private static IResult OutsideLocations() =>
        InvitationEndpoints.Problem(StatusCodes.Status403Forbidden, "outside_your_rights", "You can only manage people of your own locations.");
}
