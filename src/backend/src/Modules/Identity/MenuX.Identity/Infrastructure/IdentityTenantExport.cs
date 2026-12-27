using MenuX.Infrastructure.Export;
using MenuX.Infrastructure.Persistence;

namespace MenuX.Identity.Infrastructure;

/// <summary>
/// Identity's part of a business's export (D8-3): <c>identity.json</c> with the staff (name, email, roles, locations), waiting invitations and
/// the business's own roles. Nothing about a person's other businesses or login account. Platform role, read only.
/// </summary>
internal sealed class IdentityTenantExport(PlatformDataSource platform) : ITenantDataExport
{
    private const string Sql = """
        SELECT json_build_object(
            'staff', coalesce((
                SELECT json_agg(json_build_object(
                    'userId', u.id, 'name', u.display_name, 'email', u.email, 'status', m.status, 'memberSince', m.created_at,
                    'roles', (SELECT coalesce(json_agg(r.key ORDER BY r.key), '[]') FROM identity.membership_roles mr JOIN identity.roles r ON r.id = mr.role_id
                              WHERE mr.tenant_id = m.tenant_id AND mr.membership_id = m.id),
                    'limitedToLocationIds', (SELECT coalesce(json_agg(ml.location_id ORDER BY ml.location_id), '[]') FROM identity.membership_locations ml
                              WHERE ml.tenant_id = m.tenant_id AND ml.membership_id = m.id)) ORDER BY m.created_at, m.id)
                FROM identity.memberships m JOIN identity.users u ON u.id = m.user_id WHERE m.tenant_id = @t), '[]'),
            'waitingInvitations', coalesce((
                SELECT json_agg(json_build_object('email', i.email, 'role', r.key, 'limitedToLocationIds', i.location_ids,
                    'invitedAt', i.created_at, 'expiresAt', i.expires_at) ORDER BY i.created_at, i.id)
                FROM identity.invitations i JOIN identity.roles r ON r.id = i.role_id WHERE i.tenant_id = @t AND i.status = 'pending'), '[]'),
            'customRoles', coalesce((
                SELECT json_agg(json_build_object('key', r.key, 'name', r.name,
                    'permissions', (SELECT coalesce(json_agg(p.permission_key ORDER BY p.permission_key), '[]') FROM identity.role_permissions p WHERE p.role_id = r.id)) ORDER BY r.key)
                FROM identity.roles r WHERE r.tenant_id = @t), '[]'))::text
        """;

    public string ModuleKey => "identity";

    public async Task ExportAsync(Guid tenantId, TenantExportArchive archive, CancellationToken cancellationToken)
    {
        await using var command = platform.DataSource.CreateCommand(Sql);
        command.Parameters.AddWithValue("t", tenantId);
        var json = (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        await archive.AddJsonAsync($"{ModuleKey}.json", json, cancellationToken).ConfigureAwait(false);
    }
}
