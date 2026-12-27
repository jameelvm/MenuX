using MenuX.Audit.Contracts;
using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Tenancy;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MenuX.Identity.Application;

internal enum InvitationOutcome
{
    /// <summary>Waiting for this person's answer (view), or accepted just now.</summary>
    Ok,

    /// <summary>This person accepted it before and still belongs to the business; nothing changes.</summary>
    AlreadyAccepted,

    /// <summary>Unknown, replaced by a newer link, cancelled, used, or the inviter lost the right to give it.</summary>
    NotValid,

    /// <summary>Sent to another email address than the signed-in one.</summary>
    OtherPerson,
    Expired,

    /// <summary>The business is suspended or being deleted.</summary>
    BusinessUnavailable,

    /// <summary>The person joined the business another way.</summary>
    AlreadyMember,
}

internal sealed record InvitationView(Guid InvitationId, Guid TenantId, string BusinessName, string RoleKey, string? InvitedBy, IReadOnlyList<string> Locations);

/// <summary>
/// Viewing and accepting an invitation (D8-8), by a signed-in person who isn't a member yet: through the emailed link, or
/// from the list shown after signing in. The business comes from the invitation that belongs to the link's secret code or
/// to the person's own verified email, never from the request; the tenant context is set only for that business, in its
/// own scope, and the signed-in verified email must be the invited one before anything is shown.
/// </summary>
internal sealed class InvitationAcceptance(IServiceScopeFactory scopes, NpgsqlDataSource dataSource)
{
    public Task<(InvitationOutcome Outcome, InvitationView? View)> ViewAsync(Guid userId, string? token, CancellationToken ct) =>
        RunAsync(userId, token, accept: false, ct);

    /// <summary>Adds the person with the invited role, once: check and change are one transaction under the member lock.</summary>
    public Task<(InvitationOutcome Outcome, InvitationView? View)> AcceptAsync(Guid userId, string? token, CancellationToken ct) =>
        RunAsync(userId, token, accept: true, ct);

    /// <summary>What the person can accept right now, newest first.</summary>
    public async Task<IReadOnlyList<InvitationView>> ListAsync(Guid userId, CancellationToken ct)
    {
        var views = new List<InvitationView>();
        foreach (var found in await FindForUserAsync(userId, ct).ConfigureAwait(false))
        {
            if (await RunAsync(userId, found, null, accept: false, ct).ConfigureAwait(false) is (InvitationOutcome.Ok, { } view))
            {
                views.Add(view);
            }
        }

        return views;
    }

    /// <summary>Accepts one of the person's own waiting invitations; anyone else's answers <see cref="InvitationOutcome.NotValid"/>.</summary>
    public async Task<(InvitationOutcome Outcome, InvitationView? View)> AcceptOwnAsync(Guid userId, Guid invitationId, CancellationToken ct) =>
        (await FindForUserAsync(userId, ct).ConfigureAwait(false)).FirstOrDefault(f => f.InvitationId == invitationId) is { } found
            ? await RunAsync(userId, found, null, accept: true, ct).ConfigureAwait(false)
            : (InvitationOutcome.NotValid, null);

    private async Task<(InvitationOutcome, InvitationView?)> RunAsync(Guid userId, string? token, bool accept, CancellationToken ct) =>
        InvitationToken.TryHash(token) is { } hash && await FindAsync(hash, ct).ConfigureAwait(false) is { } found
            ? await RunAsync(userId, found, hash, accept, ct).ConfigureAwait(false)
            : (InvitationOutcome.NotValid, null);

    private async Task<(InvitationOutcome, InvitationView?)> RunAsync(Guid userId, Found found, byte[]? hash, bool accept, CancellationToken ct)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;
            services.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(found.TenantId, userId));
            var uow = services.GetRequiredService<PostgresUnitOfWork>();
            var (connection, transaction) = uow.GetOrStart();
            await MemberAccess.LockAsync(connection, transaction, found.TenantId, ct).ConfigureAwait(false);

            // Read after the lock; a link's hash is matched again because "Send again" may have replaced it meanwhile.
            if (await ReadAsync(connection, transaction, found, hash, userId, ct).ConfigureAwait(false) is not { } invitation)
            {
                return (InvitationOutcome.NotValid, null);
            }

            if (!invitation.IsForUser)
            {
                return (InvitationOutcome.OtherPerson, null);
            }

            var tenancy = services.GetRequiredService<ITenancyApi>();
            if (await tenancy.GetTenantStatusAsync(found.TenantId, ct).ConfigureAwait(false) is not { IsActive: true })
            {
                return (InvitationOutcome.BusinessUnavailable, null);
            }

            var member = await MemberAccess.FindAsync(connection, transaction, found.TenantId, userId, ct).ConfigureAwait(false);
            var role = await MemberAccess.FindSystemRoleAsync(connection, transaction, null, invitation.RoleId, ct).ConfigureAwait(false);
            if (role is null || invitation.Status == "cancelled" || (invitation.Status == "accepted" && member is null))
            {
                return (InvitationOutcome.NotValid, null);
            }

            if (invitation.Status == "pending")
            {
                if (invitation.Expired)
                {
                    return (InvitationOutcome.Expired, null);
                }

                if (member is not null)
                {
                    return (InvitationOutcome.AlreadyMember, null);
                }

                var inviter = await MemberAccess.FindAsync(connection, transaction, found.TenantId, invitation.InvitedBy, ct).ConfigureAwait(false);
                if (inviter?.MayGive(role, invitation.LocationIds) != true)
                {
                    return (InvitationOutcome.NotValid, null);
                }
            }

            var view = new InvitationView(
                found.InvitationId, found.TenantId, await tenancy.GetBusinessNameAsync(found.TenantId, ct).ConfigureAwait(false) ?? string.Empty, role.Key, invitation.InviterName,
                invitation.LocationIds.Length == 0
                    ? []
                    : [.. (await tenancy.ListPublicLocationStatesAsync(found.TenantId, ct).ConfigureAwait(false))
                        .Where(l => invitation.LocationIds.Contains(l.LocationId)).Select(l => l.State.LocationName ?? string.Empty)]);
            if (invitation.Status == "accepted")
            {
                return (InvitationOutcome.AlreadyAccepted, view);
            }

            if (accept)
            {
                var membershipId = await JoinAsync(connection, transaction, found, invitation, userId, ct).ConfigureAwait(false);
                await services.GetRequiredService<IAuditLog>().RecordAsync(new AuditEntry("invitation.accepted", "invitation", found.InvitationId.ToString(),
                    new Dictionary<string, string?> { ["role"] = role.Key, ["membershipId"] = membershipId.ToString() }), ct).ConfigureAwait(false);
                await uow.CommitAsync(ct).ConfigureAwait(false);
            }

            return (InvitationOutcome.Ok, view);
        }
    }

    private async Task<Found?> FindAsync(byte[] hash, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT tenant_id, invitation_id FROM identity.find_invitation(@h)");
        command.Parameters.AddWithValue("h", hash);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? new Found(reader.GetGuid(0), reader.GetGuid(1)) : null;
    }

    private async Task<List<Found>> FindForUserAsync(Guid userId, CancellationToken ct)
    {
        var (connection, transaction) = await TenantSession.BeginAsync(dataSource, new TenantContextValues(null, userId), ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            await using var command = new NpgsqlCommand("SELECT tenant_id, invitation_id FROM identity.my_invitations()", connection, transaction);
            var found = new List<Found>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                found.Add(new Found(reader.GetGuid(0), reader.GetGuid(1)));
            }

            return found;
        }
    }

    private static async Task<Invitation?> ReadAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Found found, byte[]? hash, Guid userId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT i.role_id, i.location_ids, i.status, i.expires_at <= now(), i.invited_by, by_user.display_name,
                   EXISTS (SELECT 1 FROM identity.users u
                           WHERE u.id = @u AND u.email = i.email AND u.status = 'active' AND u.email_verified_at IS NOT NULL)
            FROM identity.invitations i
            LEFT JOIN identity.users by_user ON by_user.id = i.invited_by
            WHERE i.tenant_id = @t AND i.id = @i
              AND (@h::bytea IS NULL OR EXISTS (SELECT 1 FROM identity.find_invitation(@h) f WHERE f.tenant_id = i.tenant_id AND f.invitation_id = i.id))
            """, connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        command.Parameters.Add(new NpgsqlParameter("h", NpgsqlTypes.NpgsqlDbType.Bytea) { Value = (object?)hash ?? DBNull.Value });
        command.Parameters.AddWithValue("t", found.TenantId);
        command.Parameters.AddWithValue("i", found.InvitationId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new Invitation(reader.GetGuid(0), reader.GetFieldValue<Guid[]>(1), reader.GetString(2), reader.GetBoolean(3), reader.GetGuid(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(6))
            : null;
    }

    private static async Task<Guid> JoinAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Found found, Invitation invitation, Guid userId, CancellationToken ct)
    {
        // Someone whose access was removed before gets the same membership row back, with the new role only.
        await using var join = new NpgsqlCommand("""
            INSERT INTO identity.memberships (tenant_id, id, user_id, status) VALUES (@t, @m, @u, 'active')
            ON CONFLICT (tenant_id, user_id) DO UPDATE SET status = 'active', updated_at = now()
            RETURNING id
            """, connection, transaction);
        join.Parameters.AddWithValue("t", found.TenantId);
        join.Parameters.AddWithValue("m", Guid.CreateVersion7());
        join.Parameters.AddWithValue("u", userId);
        var membershipId = (Guid)(await join.ExecuteScalarAsync(ct).ConfigureAwait(false))!;

        await using var rest = new NpgsqlCommand("""
            DELETE FROM identity.membership_roles WHERE tenant_id = @t AND membership_id = @m;
            DELETE FROM identity.membership_locations WHERE tenant_id = @t AND membership_id = @m;
            INSERT INTO identity.membership_roles (tenant_id, membership_id, role_id) VALUES (@t, @m, @role);
            INSERT INTO identity.membership_locations (tenant_id, membership_id, location_id) SELECT @t, @m, unnest(@locations);
            UPDATE identity.invitations SET status = 'accepted', accepted_by = @u, accepted_at = now(), updated_at = now()
            WHERE tenant_id = @t AND id = @i AND status = 'pending';
            """, connection, transaction);
        rest.Parameters.AddWithValue("t", found.TenantId);
        rest.Parameters.AddWithValue("m", membershipId);
        rest.Parameters.AddWithValue("u", userId);
        rest.Parameters.AddWithValue("i", found.InvitationId);
        rest.Parameters.AddWithValue("role", invitation.RoleId);
        rest.Parameters.AddWithValue("locations", invitation.LocationIds);
        await rest.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return membershipId;
    }

    private sealed record Found(Guid TenantId, Guid InvitationId);

    private sealed record Invitation(
        Guid RoleId, Guid[] LocationIds, string Status, bool Expired, Guid InvitedBy, string? InviterName, bool IsForUser);
}
