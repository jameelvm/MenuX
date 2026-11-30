using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Persistence;
using Npgsql;

namespace MenuX.Identity.Infrastructure;

/// <summary>
/// Identity purge (doc 07 §7.3 step 4.5, TI-12): removes the tenant's memberships, their roles and
/// location scopes, and the tenant's custom roles; deletes a user only if no other membership remains
/// (a multi-tenant user keeps their account). One transaction, platform role, no outbox writes.
/// Week 8 adds deleting the identity-provider account for removed users.
/// </summary>
internal sealed class IdentityTenantPurge(PlatformDataSource platform) : ITenantDataPurge
{
    public string ModuleKey => "identity";

    public async Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            // Users of this tenant, captured before their memberships are removed.
            var userIds = new List<Guid>();
            await using (var select = new NpgsqlCommand("SELECT DISTINCT user_id FROM identity.memberships WHERE tenant_id = @t", connection, transaction))
            {
                select.Parameters.AddWithValue("t", tenantId);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    userIds.Add(reader.GetGuid(0));
                }
            }

            long deleted = 0;
            deleted += await ExecuteAsync(connection, transaction, "DELETE FROM identity.membership_locations WHERE tenant_id = @t", tenantId, cancellationToken).ConfigureAwait(false);
            deleted += await ExecuteAsync(connection, transaction, "DELETE FROM identity.membership_roles WHERE tenant_id = @t", tenantId, cancellationToken).ConfigureAwait(false);
            deleted += await ExecuteAsync(connection, transaction, "DELETE FROM identity.memberships WHERE tenant_id = @t", tenantId, cancellationToken).ConfigureAwait(false);
            deleted += await ExecuteAsync(connection, transaction,
                "DELETE FROM identity.role_permissions WHERE role_id IN (SELECT id FROM identity.roles WHERE tenant_id = @t)", tenantId, cancellationToken).ConfigureAwait(false);
            deleted += await ExecuteAsync(connection, transaction, "DELETE FROM identity.roles WHERE tenant_id = @t", tenantId, cancellationToken).ConfigureAwait(false);

            if (userIds.Count > 0)
            {
                await using var users = new NpgsqlCommand(
                    """
                    DELETE FROM identity.users u
                    WHERE u.id = ANY (@ids)
                      AND NOT EXISTS (SELECT 1 FROM identity.memberships m WHERE m.user_id = u.id)
                    """, connection, transaction);
                users.Parameters.AddWithValue("ids", userIds.ToArray());
                deleted += await users.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return deleted;
        }
    }

    private static async Task<int> ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, Guid tenantId, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // Constant SQL; the tenant is a parameter.
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("t", tenantId);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
