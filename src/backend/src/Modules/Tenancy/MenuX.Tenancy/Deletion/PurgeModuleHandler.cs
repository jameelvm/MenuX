using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Tenancy.Deletion;

/// <summary>
/// Handles a <c>tenancy.purge_module</c> task (doc 07 §7.3 step 4; ADR-18 §6). Idempotent: the module row is claimed
/// with a conditional update plus a lease, so duplicate or late deliveries do nothing. The module's purge runs pass
/// after pass until a pass deletes nothing. Two later checks (30 minutes, then 24 hours) run the same purge again;
/// if one finds something, the checks start over, and only two clean checks make the row <c>done</c>.
/// A failure is recorded in the row and retried by the supervisor with a growing delay, not by SQS: the message is
/// acknowledged once the failure is stored. From the third failure in a row on, every failure raises the alarm.
/// </summary>
public sealed partial class PurgeModuleHandler(
    PlatformDataSource platform, IEnumerable<ITenantDataPurge> purges, IOptions<TenantDeletionOptions> options,
    ILogger<PurgeModuleHandler> logger) : IMessageHandler
{
    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var task = message.Read<PurgeModuleTask>();
        if (message.TenantId is not Guid tenantId)
        {
            throw new InvalidOperationException($"Purge task {message.MessageId} has no tenant.");
        }

        var leaseOwner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
        if (await TryClaimAsync(task, tenantId, leaseOwner, cancellationToken).ConfigureAwait(false) == 0)
        {
            LogNotClaimable(logger, task.JobId, task.Module);
            return;
        }

        long deleted = 0;
        try
        {
            var purge = purges.FirstOrDefault(p => p.ModuleKey == task.Module)
                ?? throw new InvalidOperationException($"No purge registered for module '{task.Module}'.");
            for (var pass = 1; ; pass++)
            {
                if (pass > options.Value.MaxPurgePasses)
                {
                    throw new InvalidOperationException($"Purge of {task.Module} did not converge after {options.Value.MaxPurgePasses} passes.");
                }

                long count;
                using (var passActivity = MenuXTelemetry.Source.StartActivity($"purge {task.Module}"))
                {
                    passActivity?.SetTag(MenuXTelemetry.Keys.Module, task.Module);
                    passActivity?.SetTag(MenuXTelemetry.Keys.TenantId, tenantId.ToString());
                    count = await purge.PurgeAsync(tenantId, cancellationToken).ConfigureAwait(false);
                    passActivity?.SetTag("menux.rows_deleted", count);
                }

                MenuXTelemetry.PurgeRowsDeleted.Add(count, new KeyValuePair<string, object?>(MenuXTelemetry.Keys.Module, task.Module));
                if (count == 0)
                {
                    break;
                }

                deleted += count;
                if (await RecordProgressAsync(task, leaseOwner, count, cancellationToken).ConfigureAwait(false) == 0)
                {
                    LogLeaseLost(logger, task.JobId, task.Module);
                    return;
                }
            }
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested) // a timeout is a failure; a shutdown isn't
        {
            await FailAsync(task, leaseOwner, e).ConfigureAwait(false);
            return;
        }

        await CompletePassAsync(task, leaseOwner, cancellationToken).ConfigureAwait(false);
        LogModulePurged(logger, task.JobId, task.Module, deleted);
    }

    /// <summary>
    /// Claimable, for a purging job of a deleting tenant: pending, a check that is due, or running with an expired
    /// lease. After a crash it isn't known whether the lost pass deleted something, so the checks start over.
    /// </summary>
    private Task<int> TryClaimAsync(PurgeModuleTask task, Guid tenantId, string leaseOwner, CancellationToken cancellationToken) =>
        ExecuteAsync(
            """
            UPDATE tenancy.tenant_deletion_module_status ms
            SET status = 'running', lease_owner = @owner, lease_until = now() + @lease,
                verify_stage = CASE WHEN ms.status = 'running' THEN 0 ELSE ms.verify_stage END,
                started_at = coalesce(ms.started_at, now()), attempts = ms.attempts + 1, updated_at = now()
            FROM tenancy.tenant_deletion_jobs j, tenancy.tenants t
            WHERE ms.job_id = @job AND ms.module = @module
              AND j.id = ms.job_id AND j.status = 'purging' AND j.tenant_id = @tenant
              AND t.id = j.tenant_id AND t.status = 'deleting'
              AND (ms.status = 'pending'
                   OR (ms.status = 'verifying' AND ms.verify_after <= now())
                   OR (ms.status = 'running' AND ms.lease_until < now()))
            """,
            task, leaseOwner,
            cmd =>
            {
                cmd.Parameters.AddWithValue("lease", options.Value.LeaseDuration);
                cmd.Parameters.AddWithValue("tenant", tenantId);
            },
            cancellationToken);

    /// <summary>After a pass that deleted something: counts it, starts the checks over and renews the lease (0 rows: lease lost).</summary>
    private Task<int> RecordProgressAsync(PurgeModuleTask task, string leaseOwner, long count, CancellationToken cancellationToken) =>
        ExecuteAsync(
            """
            UPDATE tenancy.tenant_deletion_module_status
            SET items_deleted = items_deleted + @count, verify_stage = 0, lease_until = now() + @lease, updated_at = now()
            WHERE job_id = @job AND module = @module AND lease_owner = @owner
            """,
            task, leaseOwner,
            cmd =>
            {
                cmd.Parameters.AddWithValue("count", count);
                cmd.Parameters.AddWithValue("lease", options.Value.LeaseDuration);
            },
            cancellationToken);

    /// <summary>The purge found nothing more: on to the next check, or done after the second clean one.</summary>
    private Task<int> CompletePassAsync(PurgeModuleTask task, string leaseOwner, CancellationToken cancellationToken) =>
        ExecuteAsync(
            """
            UPDATE tenancy.tenant_deletion_module_status
            SET status = CASE WHEN verify_stage = 2 THEN 'done' ELSE 'verifying' END,
                verify_stage = least(verify_stage + 1, 2),
                verify_after = CASE verify_stage WHEN 0 THEN now() + @first WHEN 1 THEN now() + @second END,
                next_attempt_at = CASE verify_stage WHEN 0 THEN now() + @first WHEN 1 THEN now() + @second END,
                failures = 0, last_error = NULL, lease_owner = NULL, lease_until = NULL, updated_at = now()
            WHERE job_id = @job AND module = @module AND lease_owner = @owner
            """,
            task, leaseOwner,
            cmd =>
            {
                cmd.Parameters.AddWithValue("first", options.Value.FirstCheckDelay);
                cmd.Parameters.AddWithValue("second", options.Value.SecondCheckDelay);
            },
            cancellationToken);

    private async Task FailAsync(PurgeModuleTask task, string leaseOwner, Exception error)
    {
        // Not cancellable: the failure must be stored before the message is acknowledged (a throw here means SQS retries).
        var (connection, transaction) = await platform.BeginAsync(CancellationToken.None).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            await using var command = new NpgsqlCommand(
                """
                UPDATE tenancy.tenant_deletion_module_status
                SET status = 'failed', failures = failures + 1, verify_stage = 0, verify_after = NULL,
                    next_attempt_at = now() + least(@retry * power(2, least(failures, 20)), @max),
                    last_error = left(@error, 1000), last_failed_at = now(), last_failure_code = @code,
                    total_failures = total_failures + 1, lease_owner = NULL, lease_until = NULL, updated_at = now()
                WHERE job_id = @job AND module = @module AND lease_owner = @owner
                RETURNING failures
                """, connection, transaction);
            command.Parameters.AddWithValue("retry", options.Value.RetryDelay);
            command.Parameters.AddWithValue("max", options.Value.MaxRetryDelay);
            command.Parameters.AddWithValue("error", $"{error.GetType().Name}: {error.Message}");
            command.Parameters.AddWithValue("code", PurgeFailureCodes.From(error));
            command.Parameters.AddWithValue("job", task.JobId);
            command.Parameters.AddWithValue("module", task.Module);
            command.Parameters.AddWithValue("owner", leaseOwner);
            var failures = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) as int?;
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);

            if (failures is null)
            {
                LogLeaseLost(logger, task.JobId, task.Module);
            }
            else if (failures >= options.Value.AlarmAfterFailures)
            {
                MenuXTelemetry.PurgeModulesFailing.Add(1, new KeyValuePair<string, object?>(MenuXTelemetry.Keys.Module, task.Module));
                LogModuleStuck(logger, error, task.JobId, task.Module, failures.Value);
            }
            else
            {
                LogModuleFailed(logger, error, task.JobId, task.Module, failures.Value);
            }
        }
    }

    private async Task<int> ExecuteAsync(
        string sql, PurgeModuleTask task, string leaseOwner, Action<NpgsqlCommand> bind, CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
#pragma warning disable CA2100 // Constant SQL from this class; values are parameters.
            await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
            command.Parameters.AddWithValue("job", task.JobId);
            command.Parameters.AddWithValue("module", task.Module);
            command.Parameters.AddWithValue("owner", leaseOwner);
            bind(command);
            var rows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return rows;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Purge task {JobId}/{Module} not claimable (duplicate, done or obsolete); acknowledged")]
    private static partial void LogNotClaimable(ILogger logger, Guid jobId, string module);

    [LoggerMessage(Level = LogLevel.Information, Message = "Purge task {JobId}/{Module} finished a run: {Deleted} rows deleted")]
    private static partial void LogModulePurged(ILogger logger, Guid jobId, string module, long deleted);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Purge task {JobId}/{Module} lost its lease; another worker continues")]
    private static partial void LogLeaseLost(ILogger logger, Guid jobId, string module);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Purge task {JobId}/{Module} failed ({Failures} in a row); the supervisor retries it")]
    private static partial void LogModuleFailed(ILogger logger, Exception exception, Guid jobId, string module, int failures);

    [LoggerMessage(Level = LogLevel.Error, Message = "ALARM: erasing {JobId}/{Module} failed {Failures} times in a row and needs a person; retries continue")]
    private static partial void LogModuleStuck(ILogger logger, Exception exception, Guid jobId, string module, int failures);
}
