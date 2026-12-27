using System.Globalization;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Tenancy;
using MenuX.Tenancy.Contracts;
using MenuX.Tenancy.Deletion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Tenancy.Infrastructure;

internal sealed class TenancyApi(NpgsqlDataSource dataSource, IServiceProvider services, IOptions<TenantFenceOptions> fenceOptions) : ITenancyApi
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

    public async Task<string?> GetBusinessNameAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var (connection, transaction) = await TenantSession.BeginAsync(
            dataSource, new TenantContextValues(tenantId, null), cancellationToken).ConfigureAwait(false);
        await using (connection)
        await using (transaction)
        {
            await using var command = new NpgsqlCommand("SELECT display_name FROM tenancy.tenants WHERE id = @t", connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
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
        var limits = fenceOptions.Value;
        NpgsqlConnection? connection = null;
        NpgsqlTransaction? transaction = null;
        TenantStatusSnapshot? status;

        // Transaction boundary: BEGIN … SELECT … FOR SHARE … [action] … lock check … ROLLBACK (read-only).
        try
        {
            (connection, transaction) = await TenantSession.BeginAsync(
                dataSource, new TenantContextValues(tenantId, null), cancellationToken).ConfigureAwait(false);
            await using (var limitsCommand = new NpgsqlCommand(FenceSettingsSql, connection, transaction))
            {
                limitsCommand.Parameters.AddWithValue("lock_timeout", Milliseconds(limits.LockTimeout));
                limitsCommand.Parameters.AddWithValue("hold", Milliseconds(limits.MaxHoldTime));
                limitsCommand.Parameters.AddWithValue("ka_idle", limits.KeepaliveIdleSeconds.ToString(CultureInfo.InvariantCulture));
                limitsCommand.Parameters.AddWithValue("ka_interval", limits.KeepaliveIntervalSeconds.ToString(CultureInfo.InvariantCulture));
                limitsCommand.Parameters.AddWithValue("ka_count", limits.KeepaliveCount.ToString(CultureInfo.InvariantCulture));
                await limitsCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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

            T value;
            try
            {
                value = await action(status, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception actionError)
            {
                // The action's outcome is the caller's to judge; whether the lock held is ours to report.
                var lostWhileFailing = await CheckLockAsync(connection!, transaction!, status, limits).ConfigureAwait(false);
                if (lostWhileFailing is not null)
                {
                    throw new TenantFenceLockLostException(status, lostWhileFailing, actionError);
                }

                throw;
            }

            var lost = await CheckLockAsync(connection!, transaction!, status, limits).ConfigureAwait(false);
            return lost is null
                ? new TenantFenceResult<T>(TenantFenceOutcome.Completed, status, value, null)
                : new TenantFenceResult<T>(TenantFenceOutcome.CompletedLockLost, status, value, lost);
        }
        finally
        {
            // Read-only transaction: ending it (or losing the connection) releases the share lock.
            await DisposeAsync(connection, transaction).ConfigureAwait(false);
        }
    }

    public async Task<Guid?> RequestTenantStatusRecheckAsync(Guid tenantId, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var (connection, transaction) = await TenantSession.BeginAsync(
            dataSource, new TenantContextValues(tenantId, null), cancellationToken).ConfigureAwait(false);
        await using (connection)
        await using (transaction)
        {
            var current = await ReadStatusAsync(connection, transaction, tenantId, forShare: false, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return null;
            }

            var id = await OutboxWriter.WriteAsync(connection, transaction, TenancyOutbox.Schema, new OutboundMessage(
                QueueNames.Events, TenancyEvents.TenantStatusChanged, tenantId,
                new TenantStatusChangedEvent(tenantId, current.Status, current.StatusVersion, reason)), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return id;
        }
    }

    /// <summary>
    /// Session limits for the fence transaction only (<c>set_config(…, true)</c> = SET LOCAL): lock wait, hold
    /// time (the server ends a session idle in this transaction longer than that, releasing the lock) and TCP
    /// keepalive (the server notices a vanished worker). See <see cref="TenantFenceOptions"/>.
    /// </summary>
    internal const string FenceSettingsSql =
        "SELECT set_config('lock_timeout', @lock_timeout, true), " +
        "set_config('idle_in_transaction_session_timeout', @hold, true), " +
        "set_config('tcp_keepalives_idle', @ka_idle, true), " +
        "set_config('tcp_keepalives_interval', @ka_interval, true), " +
        "set_config('tcp_keepalives_count', @ka_count, true)";

    /// <summary>
    /// After the action: proves on the <b>same</b> session and transaction that the share lock was held
    /// throughout (a session that answers here never ended, so its lock never ended). Returns null if it held,
    /// otherwise why it didn't. Not cancellable: the answer decides whether the caller must re-check.
    /// </summary>
    private static async Task<string?> CheckLockAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, TenantStatusSnapshot status, TenantFenceOptions limits)
    {
        try
        {
            await using var command = new NpgsqlCommand("SELECT status_version FROM tenancy.tenants WHERE id = @t", connection, transaction)
            {
                CommandTimeout = Math.Max(1, (int)Math.Ceiling(limits.VerifyTimeout.TotalSeconds)),
            };
            command.Parameters.AddWithValue("t", status.TenantId);
            var version = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            return version is long v && v == status.StatusVersion ? null : "status_changed";
        }
        catch (PostgresException ex) when (ex.SqlState == IdleInTransactionTimeout)
        {
            return "hold_time_exceeded";
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException or IOException or ObjectDisposedException)
        {
            return "session_lost";
        }
    }

    /// <summary>SQLSTATE 25P03 idle_in_transaction_session_timeout.</summary>
    private const string IdleInTransactionTimeout = "25P03";

    private static string Milliseconds(TimeSpan value) =>
        Math.Max(1, (long)value.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);

    private static async Task<TenantStatusSnapshot?> ReadStatusAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, bool forShare, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            forShare
                ? "SELECT status, status_version, previous_status FROM tenancy.tenants WHERE id = @t FOR SHARE"
                : "SELECT status, status_version, previous_status FROM tenancy.tenants WHERE id = @t",
            connection, transaction);
        command.Parameters.AddWithValue("t", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new TenantStatusSnapshot(tenantId, reader.GetString(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetString(2))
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
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or IOException or ObjectDisposedException)
        {
            // The lock ends with the session anyway.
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

    public async Task<IReadOnlyList<Guid>> ListTenantLocationIdsAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var (connection, transaction) = await TenantSession.BeginAsync(
            dataSource, new TenantContextValues(tenantId, null), cancellationToken).ConfigureAwait(false);
        await using (connection)
        await using (transaction)
        {
            await using var command = new NpgsqlCommand(
                "SELECT id FROM tenancy.locations WHERE tenant_id = @t ORDER BY id", connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            var ids = new List<Guid>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }

            return ids;
        }
    }

    public async Task<PublicLocationState?> GetPublicLocationStateAsync(Guid tenantId, Guid locationId, CancellationToken cancellationToken = default)
    {
        var (connection, transaction) = await TenantSession.BeginAsync(
            dataSource, new TenantContextValues(tenantId, null), cancellationToken).ConfigureAwait(false);
        await using (connection)
        await using (transaction)
        {
            await using var command = new NpgsqlCommand(
                "SELECT t.status, t.status_version, t.market_pack, t.default_language, t.supported_languages, l.status, l.timezone, " +
                "t.display_name, l.name, l.price_display::text " +
                "FROM tenancy.tenants t LEFT JOIN tenancy.locations l ON l.tenant_id = t.id AND l.id = @l WHERE t.id = @t",
                connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            command.Parameters.AddWithValue("l", locationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return new PublicLocationState(
                new TenantStatusSnapshot(tenantId, reader.GetString(0), reader.GetInt64(1)),
                reader.GetString(2), reader.GetString(3), reader.GetFieldValue<string[]>(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                LocationPriceDisplay.Parse(reader.IsDBNull(9) ? null : reader.GetString(9)));
        }
    }

    public async Task<LocationRoute?> GetLocationRouteAsync(Guid tenantId, Guid locationId, CancellationToken cancellationToken = default)
    {
        var (connection, transaction) = await TenantSession.BeginAsync(
            dataSource, new TenantContextValues(tenantId, null), cancellationToken).ConfigureAwait(false);
        await using (connection)
        await using (transaction)
        {
            await using var command = new NpgsqlCommand(
                "SELECT t.slug, l.slug FROM tenancy.tenants t JOIN tenancy.locations l ON l.tenant_id = t.id AND l.id = @l WHERE t.id = @t",
                connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            command.Parameters.AddWithValue("l", locationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? new LocationRoute(tenantId, locationId, reader.GetString(0), reader.GetString(1))
                : null;
        }
    }

    public async Task<IReadOnlyList<PublicLocationEntry>> ListPublicLocationStatesAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var (connection, transaction) = await TenantSession.BeginAsync(
            dataSource, new TenantContextValues(tenantId, null), cancellationToken).ConfigureAwait(false);
        await using (connection)
        await using (transaction)
        {
            await using var command = new NpgsqlCommand(
                "SELECT t.status, t.status_version, t.market_pack, t.default_language, t.supported_languages, l.id, l.status, l.timezone, t.previous_status, " +
                "t.display_name, l.name, l.price_display::text " +
                "FROM tenancy.tenants t JOIN tenancy.locations l ON l.tenant_id = t.id WHERE t.id = @t ORDER BY l.id",
                connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            var entries = new List<PublicLocationEntry>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entries.Add(new PublicLocationEntry(reader.GetGuid(5), new PublicLocationState(
                    new TenantStatusSnapshot(tenantId, reader.GetString(0), reader.GetInt64(1), reader.IsDBNull(8) ? null : reader.GetString(8)),
                    reader.GetString(2), reader.GetString(3), reader.GetFieldValue<string[]>(4), reader.GetString(6), reader.GetString(7),
                    reader.GetString(9), reader.GetString(10), LocationPriceDisplay.Parse(reader.GetString(11)))));
            }

            return entries;
        }
    }

    public async Task<IReadOnlyList<TenantStatusSnapshot>> ListTenantsForReconcilerAsync(CancellationToken cancellationToken = default)
    {
        var platform = (PlatformDataSource?)services.GetService(typeof(PlatformDataSource))
            ?? throw new InvalidOperationException("The reconciler needs the platform data source (worker host).");
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection)
        await using (transaction)
        {
            await using var command = new NpgsqlCommand(
                $"SELECT id, status, status_version, previous_status FROM tenancy.tenants " +
                $"WHERE status NOT IN ('{TenantStatuses.Deleting}', '{TenantStatuses.Deleted}') ORDER BY id",
                connection, transaction);
            var tenants = new List<TenantStatusSnapshot>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                tenants.Add(new TenantStatusSnapshot(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
            }

            return tenants;
        }
    }

    public async Task<IReadOnlyList<TenantStatusSnapshot>> ListTenantsForTakedownAsync(DateTimeOffset changedSince, CancellationToken cancellationToken = default)
    {
        var platform = (PlatformDataSource?)services.GetService(typeof(PlatformDataSource))
            ?? throw new InvalidOperationException("The takedown reconciler needs the platform data source (worker host).");
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection)
        await using (transaction)
        {
            await using var command = new NpgsqlCommand(
                $"SELECT id, status, status_version FROM tenancy.tenants " +
                $"WHERE status NOT IN ('{TenantStatuses.Deleting}', '{TenantStatuses.Deleted}') " +
                $"AND (status <> '{TenantStatuses.Active}' OR status_changed_at >= @since) ORDER BY id",
                connection, transaction);
            command.Parameters.AddWithValue("since", changedSince);
            var tenants = new List<TenantStatusSnapshot>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                tenants.Add(new TenantStatusSnapshot(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2)));
            }

            return tenants;
        }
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
