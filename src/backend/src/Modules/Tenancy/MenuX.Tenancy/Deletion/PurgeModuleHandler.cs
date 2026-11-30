using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Tenancy.Deletion;

/// <summary>
/// Handles a <c>tenancy.purge_module</c> task (doc 07 §7.3 step 4; ADR-18 §6). Idempotent: the module row
/// is claimed with a conditional update plus a lease, so duplicate or late deliveries do nothing. The
/// module's purge runs pass after pass until a pass deletes nothing; then the row is <c>done</c>.
/// On failure the lease is released, the error recorded and the message retried by SQS.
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
        if (!await TryClaimAsync(task, tenantId, leaseOwner, cancellationToken).ConfigureAwait(false))
        {
            LogNotClaimable(logger, task.JobId, task.Module);
            return;
        }

        var purge = purges.FirstOrDefault(p => p.ModuleKey == task.Module);
        if (purge is null)
        {
            await ReleaseAsync(task, leaseOwner, "failed", $"No purge registered for module '{task.Module}'.", cancellationToken).ConfigureAwait(false);
            return;
        }

        long deleted = 0;
        try
        {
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
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await ReleaseAsync(task, leaseOwner, "pending", $"{e.GetType().Name}: {e.Message}", cancellationToken).ConfigureAwait(false);
            throw;
        }

        await CompleteAsync(task, leaseOwner, deleted, cancellationToken).ConfigureAwait(false);
        LogModulePurged(logger, task.JobId, task.Module, deleted);
    }

    private async Task<bool> TryClaimAsync(PurgeModuleTask task, Guid tenantId, string leaseOwner, CancellationToken cancellationToken)
    {
        // Claimable: pending, or running with an expired lease (crash recovery), for a purging job of a deleting tenant.
        const string sql = """
            UPDATE tenancy.tenant_deletion_module_status ms
            SET status = 'running', lease_owner = @owner, lease_until = now() + @lease,
                attempts = ms.attempts + 1, updated_at = now()
            FROM tenancy.tenant_deletion_jobs j, tenancy.tenants t
            WHERE ms.job_id = @job AND ms.module = @module
              AND j.id = ms.job_id AND j.status = 'purging' AND j.tenant_id = @tenant
              AND t.id = j.tenant_id AND t.status = 'deleting'
              AND (ms.status = 'pending' OR (ms.status = 'running' AND ms.lease_until < now()))
            """;
        return await ExecuteAsync(sql, cmd =>
        {
            cmd.Parameters.AddWithValue("owner", leaseOwner);
            cmd.Parameters.AddWithValue("lease", options.Value.LeaseDuration);
            cmd.Parameters.AddWithValue("job", task.JobId);
            cmd.Parameters.AddWithValue("module", task.Module);
            cmd.Parameters.AddWithValue("tenant", tenantId);
        }, cancellationToken).ConfigureAwait(false) == 1;
    }

    private Task<int> CompleteAsync(PurgeModuleTask task, string leaseOwner, long deleted, CancellationToken cancellationToken) =>
        ExecuteAsync(
            """
            UPDATE tenancy.tenant_deletion_module_status
            SET status = 'done', items_deleted = items_deleted + @deleted, lease_owner = NULL, lease_until = NULL,
                next_attempt_at = NULL, last_error = NULL, updated_at = now()
            WHERE job_id = @job AND module = @module AND lease_owner = @owner
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("deleted", deleted);
                cmd.Parameters.AddWithValue("job", task.JobId);
                cmd.Parameters.AddWithValue("module", task.Module);
                cmd.Parameters.AddWithValue("owner", leaseOwner);
            },
            cancellationToken);

    private Task<int> ReleaseAsync(PurgeModuleTask task, string leaseOwner, string status, string error, CancellationToken cancellationToken) =>
        ExecuteAsync(
            """
            UPDATE tenancy.tenant_deletion_module_status
            SET status = @status, lease_owner = NULL, lease_until = NULL, last_error = left(@error, 1000),
                next_attempt_at = now() + @retry, updated_at = now()
            WHERE job_id = @job AND module = @module AND lease_owner = @owner
            """,
            cmd =>
            {
                cmd.Parameters.AddWithValue("status", status);
                cmd.Parameters.AddWithValue("error", error);
                cmd.Parameters.AddWithValue("retry", options.Value.RetryDelay);
                cmd.Parameters.AddWithValue("job", task.JobId);
                cmd.Parameters.AddWithValue("module", task.Module);
                cmd.Parameters.AddWithValue("owner", leaseOwner);
            },
            CancellationToken.None);

    private async Task<int> ExecuteAsync(string sql, Action<NpgsqlCommand> bind, CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
#pragma warning disable CA2100 // Constant SQL from this class; values are parameters.
            await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
            bind(command);
            var rows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return rows;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Purge task {JobId}/{Module} not claimable (duplicate, done or obsolete); acknowledged")]
    private static partial void LogNotClaimable(ILogger logger, Guid jobId, string module);

    [LoggerMessage(Level = LogLevel.Information, Message = "Purge task {JobId}/{Module} done: {Deleted} rows deleted")]
    private static partial void LogModulePurged(ILogger logger, Guid jobId, string module, long deleted);
}
