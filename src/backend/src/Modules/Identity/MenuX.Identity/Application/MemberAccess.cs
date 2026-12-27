using MenuX.Identity.Contracts;
using MenuX.Identity.Infrastructure;
using MenuX.Infrastructure.Persistence;
using Npgsql;

namespace MenuX.Identity.Application;

/// <summary>
/// Reads and guards who belongs to a business. Every change of members or their roles first takes the business's member
/// lock and then reads the caller's rights again, so two changes at the same moment see each other: the last owner can't
/// be removed twice over, and someone who just lost access can't finish a change with rights cached for up to 60 s.
/// </summary>
internal static class MemberAccess
{
    /// <summary>One member change at a time per business, until the transaction ends.</summary>
    public static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('menux.members:' || @t, 0))", connection, transaction);
        command.Parameters.AddWithValue("t", tenantId.ToString("D"));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Takes the member lock and returns the caller's current rights; null if they may no longer manage members.</summary>
    public static async Task<ResolvedMembership?> LockAndAuthorizeAsync(PostgresUnitOfWork uow, Guid tenantId, Guid userId, CancellationToken ct)
    {
        var (connection, transaction) = uow.GetOrStart();
        await LockAsync(connection, transaction, tenantId, ct).ConfigureAwait(false);
        var caller = await FindAsync(connection, transaction, tenantId, userId, ct).ConfigureAwait(false);
        return caller?.Permissions.Contains(Permissions.MemberManage) == true ? caller : null;
    }

    /// <summary>The user's active membership with its permissions and location scope, or null.</summary>
    public static async Task<ResolvedMembership?> FindAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, Guid userId, CancellationToken ct)
    {
        await using var membershipCommand = new NpgsqlCommand(
            "SELECT id FROM identity.memberships WHERE tenant_id = @t AND user_id = @u AND status = 'active'", connection, transaction);
        membershipCommand.Parameters.AddWithValue("t", tenantId);
        membershipCommand.Parameters.AddWithValue("u", userId);
        if (await membershipCommand.ExecuteScalarAsync(ct).ConfigureAwait(false) is not Guid membershipId)
        {
            return null;
        }

        var permissions = new HashSet<string>(StringComparer.Ordinal);
        await using (var permissionCommand = new NpgsqlCommand("""
            SELECT DISTINCT rp.permission_key
            FROM identity.membership_roles mr
            JOIN identity.role_permissions rp ON rp.role_id = mr.role_id
            WHERE mr.tenant_id = @t AND mr.membership_id = @m
            """, connection, transaction))
        {
            permissionCommand.Parameters.AddWithValue("t", tenantId);
            permissionCommand.Parameters.AddWithValue("m", membershipId);
            await using var reader = await permissionCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                permissions.Add(reader.GetString(0));
            }
        }

        var locations = new List<Guid>();
        await using (var locationCommand = new NpgsqlCommand(
            "SELECT location_id FROM identity.membership_locations WHERE tenant_id = @t AND membership_id = @m", connection, transaction))
        {
            locationCommand.Parameters.AddWithValue("t", tenantId);
            locationCommand.Parameters.AddWithValue("m", membershipId);
            await using var reader = await locationCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                locations.Add(reader.GetGuid(0));
            }
        }

        return new ResolvedMembership(tenantId, membershipId, permissions, locations.Count == 0 ? null : locations);
    }

    /// <summary>
    /// D5-8 for people: a member limited to some locations may only act on people limited to those locations. An empty set
    /// means the whole business.
    /// </summary>
    public static bool Covers(this ResolvedMembership member, IReadOnlyCollection<Guid> locationIds) =>
        member.LocationScope is not { } scope || (locationIds.Count > 0 && locationIds.All(scope.Contains));

    /// <summary>
    /// D8-8: nobody gives more than they have. Only an owner can make another owner, and every permission of the role must
    /// be one of the inviter's own.
    /// </summary>
    public static bool MayGive(this ResolvedMembership member, InvitedRole role, IReadOnlyCollection<Guid> locationIds) =>
        member.Permissions.Contains(Permissions.MemberManage)
        && (role.Key != Roles.Owner || member.Permissions.Contains(Permissions.TenantDelete))
        && role.Permissions.All(member.Permissions.Contains)
        && member.Covers(locationIds);

    /// <summary>A system role (custom roles can't be invited yet) by its key or ID, or null.</summary>
    public static async Task<InvitedRole?> FindSystemRoleAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string? key, Guid? id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT r.id, r.key, array(SELECT p.permission_key FROM identity.role_permissions p WHERE p.role_id = r.id)
            FROM identity.roles r WHERE r.tenant_id IS NULL AND (r.key = @key OR r.id = @id)
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("key", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)key ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)id ?? DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new InvitedRole(reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<string[]>(2))
            : null;
    }

    /// <summary>Active owners, read after the member lock; a business always keeps at least one (doc 08 §4.2).</summary>
    public static async Task<bool> HasOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM identity.memberships m
            JOIN identity.membership_roles mr ON mr.tenant_id = m.tenant_id AND mr.membership_id = m.id
            WHERE m.tenant_id = @t AND m.status = 'active' AND mr.role_id = @owner)
            """, connection, transaction);
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("owner", IdentityApi.OwnerRoleId);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }
}

internal sealed record InvitedRole(Guid Id, string Key, IReadOnlyList<string> Permissions);
