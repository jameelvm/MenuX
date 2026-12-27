using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Persistence;
using Npgsql;

namespace MenuX.Identity.Infrastructure;

/// <summary>
/// Identity purge (doc 07 §7.3 step 4.5, TI-12): removes the tenant's invitations, memberships, their roles and
/// location scopes, and the tenant's custom roles; deletes a user only if no other membership remains
/// (a multi-tenant user keeps their account), and never a Super Admin (D8-7). One transaction, platform role, no outbox writes. The same
/// transaction lists the removed users' login accounts; they are deleted at the identity provider afterwards and
/// taken off the list only when it confirms, so a crash or an outage never leaves an account behind unnoticed.
/// </summary>
internal sealed class IdentityTenantPurge(PlatformDataSource platform, IIdentityProviderAccounts accounts) : ITenantDataPurge
{
    /// <summary>SQL for the advisory lock of one login account (parameters <c>i</c> = issuer, <c>s</c> = subject).</summary>
    internal const string AccountLockKey = "hashtextextended('menux.account:' || @i || ' ' || @s, 0)";

    public string ModuleKey => "identity";

    public async Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await PurgeRowsAsync(tenantId, cancellationToken).ConfigureAwait(false)
        + await DeleteAccountsAsync(tenantId, cancellationToken).ConfigureAwait(false);

    private async Task<long> DeleteAccountsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var listed = new List<(string Issuer, string Subject)>();
        await using (var command = platform.DataSource.CreateCommand("SELECT idp_issuer, idp_subject FROM identity.account_deletions WHERE tenant_id = @t"))
        {
            command.Parameters.AddWithValue("t", tenantId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                listed.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (issuer, subject) in listed)
        {
            await DeleteAccountAsync(tenantId, issuer, subject, cancellationToken).ConfigureAwait(false);
        }

        return listed.Count;
    }

    /// <summary>
    /// One account, under a lock that the first login of the same account also needs (<see cref="AccountLockKey"/>): nobody
    /// can become a user between the check and the provider's answer. The provider call is limited to seconds.
    /// </summary>
    private async Task DeleteAccountAsync(Guid tenantId, string issuer, string subject, CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            await using (var wait = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({AccountLockKey})", connection, transaction))
            {
                wait.Parameters.AddWithValue("i", issuer);
                wait.Parameters.AddWithValue("s", subject);
                await wait.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Its own statement after the lock, so it sees a login that just committed. Someone who signed in again has a
            // new MenuX user: their account stays.
            await using (var check = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM identity.users WHERE idp_issuer = @i AND idp_subject = @s)", connection, transaction))
            {
                check.Parameters.AddWithValue("i", issuer);
                check.Parameters.AddWithValue("s", subject);
                if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is false)
                {
                    await accounts.DeleteAsync(issuer, subject, cancellationToken).ConfigureAwait(false);
                }
            }

            await using var done = new NpgsqlCommand(
                "DELETE FROM identity.account_deletions WHERE tenant_id = @t AND idp_issuer = @i AND idp_subject = @s", connection, transaction);
            done.Parameters.AddWithValue("t", tenantId);
            done.Parameters.AddWithValue("i", issuer);
            done.Parameters.AddWithValue("s", subject);
            await done.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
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
            deleted += await ExecuteAsync(connection, transaction, "DELETE FROM identity.invitations WHERE tenant_id = @t", tenantId, cancellationToken).ConfigureAwait(false);
            deleted += await ExecuteAsync(connection, transaction, "DELETE FROM identity.outbox WHERE tenant_id = @t", tenantId, cancellationToken).ConfigureAwait(false);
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
                          AND NOT EXISTS (SELECT 1 FROM identity.platform_admins a WHERE a.user_id = u.id)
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
