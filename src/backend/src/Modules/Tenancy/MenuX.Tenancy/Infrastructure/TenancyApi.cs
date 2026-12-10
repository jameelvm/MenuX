using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Tenancy;
using MenuX.Tenancy.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MenuX.Tenancy.Infrastructure;

internal sealed class TenancyApi(NpgsqlDataSource dataSource, IServiceProvider services) : ITenancyApi
{
    public async Task<TenantState?> GetTenantStateAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var (connection, transaction) = await TenantSession.BeginAsync(
            dataSource, new TenantContextValues(tenantId, null), cancellationToken).ConfigureAwait(false);
        await using (connection)
        await using (transaction)
        {
            await using var command = new NpgsqlCommand(
                "SELECT status, plan_key, subscription_status, trial_ends_at FROM tenancy.tenants WHERE id = @t",
                connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return new TenantState(
                tenantId, reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3));
        }
    }

    public async Task<TenantStatusSnapshot?> GetTenantStatusAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var (connection, transaction) = await TenantSession.BeginAsync(
            dataSource, new TenantContextValues(tenantId, null), cancellationToken).ConfigureAwait(false);
        await using (connection)
        await using (transaction)
        {
            return await ReadStatusAsync(connection, transaction, tenantId, forShare: false, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<TenantFenceResult<T>> RunWhileTenantActiveAsync<T>(
        Guid tenantId, Func<TenantStatusSnapshot, CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        NpgsqlConnection? connection = null;
        NpgsqlTransaction? transaction = null;
        TenantStatusSnapshot? status;
        try
        {
            (connection, transaction) = await TenantSession.BeginAsync(
                dataSource, new TenantContextValues(tenantId, null), cancellationToken).ConfigureAwait(false);
            await using (var timeout = new NpgsqlCommand(LockTimeoutSql, connection, transaction))
            {
                await timeout.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            status = await ReadStatusAsync(connection, transaction, tenantId, forShare: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            await DisposeAsync(connection, transaction).ConfigureAwait(false);
            var reason = ex is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable } ? "lock_timeout" : "status_unreadable";
            return new TenantFenceResult<T>(TenantFenceOutcome.Unverified, null, default, reason);
        }
        catch
        {
            await DisposeAsync(connection, transaction).ConfigureAwait(false);
            throw;
        }

        try
        {
            if (status is not { IsActive: true })
            {
                return new TenantFenceResult<T>(TenantFenceOutcome.NotActive, status, default, status?.Status ?? "not_found");
            }

            var value = await action(status, cancellationToken).ConfigureAwait(false);
            return new TenantFenceResult<T>(TenantFenceOutcome.Completed, status, value, null);
        }
        finally
        {
            // Read-only transaction: ending it (or closing the connection) releases the share lock.
            await DisposeAsync(connection, transaction).ConfigureAwait(false);
        }
    }

    /// <summary>D5-7: lock timeout ≈ 2 s while waiting for the tenant row (a status change holds it briefly).</summary>
    internal const string LockTimeoutSql = "SET LOCAL lock_timeout = '2s'";

    private static async Task<TenantStatusSnapshot?> ReadStatusAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, bool forShare, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            forShare
                ? "SELECT status, status_version FROM tenancy.tenants WHERE id = @t FOR SHARE"
                : "SELECT status, status_version FROM tenancy.tenants WHERE id = @t",
            connection, transaction);
        command.Parameters.AddWithValue("t", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new TenantStatusSnapshot(tenantId, reader.GetString(0), reader.GetInt64(1))
            : null;
    }

    private static async Task DisposeAsync(NpgsqlConnection? connection, NpgsqlTransaction? transaction)
    {
        try
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false); // rolls back if still open
            }
        }
        catch (NpgsqlException)
        {
            // The lock ends with the connection anyway.
        }

        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<bool> LocationsBelongToTenantAsync(IReadOnlyCollection<Guid> locationIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(locationIds);
        if (locationIds.Count == 0)
        {
            return true;
        }

        var db = (TenancyDbContext)services.GetService(typeof(TenancyDbContext))!;
        var distinct = locationIds.Distinct().ToList();
        var found = await db.Locations.CountAsync(l => distinct.Contains(l.Id), cancellationToken).ConfigureAwait(false);
        return found == distinct.Count;
    }

    public async Task<TenantProfile?> GetCurrentTenantProfileAsync(CancellationToken cancellationToken = default)
    {
        if (((ITenantContext)services.GetService(typeof(ITenantContext))!).TenantId is not Guid tenantId)
        {
            return null;
        }

        var db = (TenancyDbContext)services.GetService(typeof(TenancyDbContext))!;
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tenantId, cancellationToken).ConfigureAwait(false);
        return tenant is null
            ? null
            : new TenantProfile(tenant.Id, tenant.MarketPack, tenant.DefaultCurrency, tenant.DefaultLanguage, tenant.SupportedLanguages);
    }
}

/// <summary>
/// Placeholder billing policy: allows every operation. "Restaurant usage requires an active subscription
/// or an eligible free trial" (product owner, 2026-11-23), but no trial duration, pricing or access rules
/// are defined yet (billing phase, U7). Replace this registration when the rules are decided.
/// </summary>
internal sealed class BillingRulesPendingAccessPolicy : ITenantAccessPolicy
{
    public TenantAccessDecision Evaluate(TenantState state, TenantOperation operation) => TenantAccessDecision.Allow;
}
