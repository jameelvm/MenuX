using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Persistence;
using Npgsql;

namespace MenuX.Tenancy.Deletion;

/// <summary>
/// Tenancy purge: the tenant's locations (later also settings and feature flags). The tenant row itself
/// stays, set to <c>deleted</c> by the supervisor when every module is done. Platform role, no outbox writes.
/// </summary>
internal sealed class TenancyTenantPurge(PlatformDataSource platform) : ITenantDataPurge
{
    public string ModuleKey => "tenancy";

    public async Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            await using var command = new NpgsqlCommand("DELETE FROM tenancy.locations WHERE tenant_id = @t", connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return deleted;
        }
    }
}
