using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Persistence;
using Npgsql;

namespace MenuX.Audit.Infrastructure;

/// <summary>
/// Audit purge: a deleted tenant's audit events are deleted with the tenant (doc 08 §6); the minimal
/// deletion record stays in <c>tenancy.tenant_deletion_jobs</c>. Platform role, no outbox writes.
/// The Super Admins' events about the business stay, without the text of the suspension reasons (D8-9).
/// </summary>
internal sealed class AuditTenantPurge(PlatformDataSource platform) : ITenantDataPurge
{
    public string ModuleKey => "audit";

    public async Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            await using var command = new NpgsqlCommand("DELETE FROM audit.audit_events WHERE tenant_id = @t", connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            long deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var reasons = new NpgsqlCommand("SELECT audit.erase_suspension_reasons(@t)", connection, transaction);
            reasons.Parameters.AddWithValue("t", tenantId);
            deleted += (long)(await reasons.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return deleted;
        }
    }
}
