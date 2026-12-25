using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Persistence;
using Npgsql;

namespace MenuX.Identity.Infrastructure;

/// <summary>
/// Identity purge (doc 07 §7.3 step 4.5, TI-12): removes the tenant's memberships, their roles and
/// location scopes, and the tenant's custom roles; deletes a user only if no other membership remains
/// (a multi-tenant user keeps their account). One transaction, platform role, no outbox writes. The same
/// transaction lists the removed users' login accounts; they are deleted at the identity provider afterwards and
/// taken off the list only when it confirms, so a crash or an outage never leaves an account behind unnoticed.
/// </summary>
internal sealed class IdentityTenantPurge(PlatformDataSource platform, IIdentityProviderAccounts accounts) : ITenantDataPurge
{
    public string ModuleKey => "identity";

    public async Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await PurgeRowsAsync(tenantId, cancellationToken).ConfigureAwait(false)
        + await DeleteAccountsAsync(tenantId, cancellationToken).ConfigureAwait(false);

    private async Task<long> DeleteAccountsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        // Someone who signed in again since then has a new MenuX user: their account stays.
        const string select = """
            SELECT d.idp_issuer, d.idp_subject,
                   EXISTS (SELECT 1 FROM identity.users u WHERE u.idp_issuer = d.idp_issuer AND u.idp_subject = d.idp_subject)
            FROM identity.account_deletions d WHERE d.tenant_id = @t
            """;
        var listed = new List<(string Issuer, string Subject, bool InUse)>();
        await using (var command = platform.DataSource.CreateCommand(select))
        {
            command.Parameters.AddWithValue("t", tenantId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                listed.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
            }
        }

        foreach (var (issuer, subject, inUse) in listed)
        {
            if (!inUse)
            {
                await accounts.DeleteAsync(issuer, subject, cancellationToken).ConfigureAwait(false);
            }

            await using var done = platform.DataSource.CreateCommand(
                "DELETE FROM identity.account_deletions WHERE tenant_id = @t AND idp_issuer = @i AND idp_subject = @s");
            done.Parameters.AddWithValue("t", tenantId);
            done.Parameters.AddWithValue("i", issuer);
            done.Parameters.AddWithValue("s", subject);
            await done.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return listed.Count;
    }

    private async Task<long> PurgeRowsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            // One identity purge at a time: two businesses erased together would each still see the other's membership
            // of a shared user, and neither would delete that user.
            await using (var turn = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('menux.identity_purge'))", connection, transaction))
            {
                await turn.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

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
                    WITH removed AS (
                        DELETE FROM identity.users u
                        WHERE u.id = ANY (@ids)
                          AND NOT EXISTS (SELECT 1 FROM identity.memberships m WHERE m.user_id = u.id)
                        RETURNING u.idp_issuer, u.idp_subject)
                    INSERT INTO identity.account_deletions (tenant_id, idp_issuer, idp_subject)
                    SELECT @t, idp_issuer, idp_subject FROM removed
                    ON CONFLICT DO NOTHING
                    """, connection, transaction);
                users.Parameters.AddWithValue("t", tenantId);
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
