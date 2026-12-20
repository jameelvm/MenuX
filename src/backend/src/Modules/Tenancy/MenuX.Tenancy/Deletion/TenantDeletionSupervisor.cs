using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Telemetry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Tenancy.Deletion;

/// <summary>The task message for one module purge (identifiers only, ADR-18 §4).</summary>
public sealed record PurgeModuleTask(Guid JobId, string Module);

/// <summary>
/// Tenant deletion supervisor — week-2 skeleton (doc 07 §7.3 steps 2, 4 and 5; TI-10). Runs as the
/// platform role. Each pass:
/// <list type="number">
/// <item>Start: a <c>pending_deletion</c> tenant whose grace period has ended becomes <c>deleting</c>; a job
/// and one module row per registered <see cref="ITenantDataPurge"/> are created, due after the quiet period.</item>
/// <item>Enqueue: for each due pending module row, a <c>tenancy.purge_module</c> task is written to the
/// outbox in the same transaction (the relay sends it to the <c>tenancy</c> queue).</item>
/// <item>Finalize: a job whose module rows are all <c>done</c> is completed and the tenant set to <c>deleted</c>.</item>
/// </list>
/// Not in the skeleton (week 8): delayed verification passes (30 min, 24 h), failed-row back-off with an
/// alarm after 3 failures, S3 and DynamoDB purges, identity-provider accounts, the platform audit event.
/// </summary>
public sealed partial class TenantDeletionSupervisor(
    PlatformDataSource platform, IEnumerable<ITenantDataPurge> purges, IOptions<TenantDeletionOptions> options,
    ILogger<TenantDeletionSupervisor> logger)
{
    public const string PurgeModuleMessageType = "tenancy.purge_module";

    private readonly string[] _modules = [.. purges.Select(p => p.ModuleKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        // One span per pass; the purge tasks it enqueues continue this trace through the outbox and SQS.
        using var activity = MenuXTelemetry.Source.StartActivity("tenant deletion supervisor", System.Diagnostics.ActivityKind.Internal, parentContext: default);
        await StartDueJobsAsync(cancellationToken).ConfigureAwait(false);
        await EnqueueDueModulesAsync(cancellationToken).ConfigureAwait(false);
        await FinalizeCompletedJobsAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StartDueJobsAsync(CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            var due = new List<(Guid TenantId, DateTimeOffset RequestedAt)>();
            await using (var select = new NpgsqlCommand(
                """
                SELECT id, deletion_requested_at FROM tenancy.tenants
                WHERE status = 'pending_deletion' AND deletion_requested_at <= now() - @grace
                FOR UPDATE SKIP LOCKED
                """, connection, transaction))
            {
                select.Parameters.AddWithValue("grace", options.Value.GracePeriod);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    due.Add((reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1)));
                }
            }

            foreach (var (tenantId, requestedAt) in due)
            {
                var jobId = Guid.CreateVersion7();
                await using var start = new NpgsqlCommand(
                    """
                    UPDATE tenancy.tenants SET status = 'deleting', updated_at = now(), row_version = row_version + 1 WHERE id = @tenant;
                    INSERT INTO tenancy.tenant_deletion_jobs (id, tenant_id, requested_at, grace_until, status)
                        VALUES (@job, @tenant, @requested, @requested + @grace, 'purging');
                    INSERT INTO tenancy.tenant_deletion_module_status (job_id, module, status, next_attempt_at)
                        SELECT @job, m, 'pending', now() + @quiet FROM unnest(@modules) AS m;
                    """, connection, transaction);
                start.Parameters.AddWithValue("tenant", tenantId);
                start.Parameters.AddWithValue("job", jobId);
                start.Parameters.AddWithValue("requested", requestedAt);
                start.Parameters.AddWithValue("grace", options.Value.GracePeriod);
                start.Parameters.AddWithValue("quiet", options.Value.QuietPeriod);
                start.Parameters.AddWithValue("modules", _modules);
                await start.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                MenuXTelemetry.DeletionJobs.Add(1, new KeyValuePair<string, object?>("menux.event", "started"));
                LogJobStarted(logger, jobId, tenantId, _modules.Length);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnqueueDueModulesAsync(CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            var due = new List<(Guid JobId, string Module, Guid TenantId)>();
            await using (var select = new NpgsqlCommand(
                """
                SELECT ms.job_id, ms.module, j.tenant_id
                FROM tenancy.tenant_deletion_module_status ms
                JOIN tenancy.tenant_deletion_jobs j ON j.id = ms.job_id
                WHERE ms.status = 'pending' AND ms.next_attempt_at <= now() AND j.status = 'purging'
                FOR UPDATE OF ms SKIP LOCKED
                """, connection, transaction))
            {
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    due.Add((reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2)));
                }
            }

            foreach (var (jobId, module, tenantId) in due)
            {
                await OutboxWriter.WriteAsync(connection, transaction, TenancyOutbox.Schema,
                    new OutboundMessage(QueueNames.Tenancy, PurgeModuleMessageType, tenantId, new PurgeModuleTask(jobId, module)),
                    cancellationToken).ConfigureAwait(false);

                await using var update = new NpgsqlCommand(
                    """
                    UPDATE tenancy.tenant_deletion_module_status
                    SET next_attempt_at = now() + @requeue, updated_at = now()
                    WHERE job_id = @job AND module = @module
                    """, connection, transaction);
                update.Parameters.AddWithValue("requeue", options.Value.RequeueAfter);
                update.Parameters.AddWithValue("job", jobId);
                update.Parameters.AddWithValue("module", module);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task FinalizeCompletedJobsAsync(CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            var completed = new List<(Guid JobId, Guid TenantId)>();
            await using (var select = new NpgsqlCommand(
                """
                SELECT j.id, j.tenant_id FROM tenancy.tenant_deletion_jobs j
                WHERE j.status = 'purging'
                  AND NOT EXISTS (SELECT 1 FROM tenancy.tenant_deletion_module_status ms
                                  WHERE ms.job_id = j.id AND ms.status <> 'done')
                FOR UPDATE SKIP LOCKED
                """, connection, transaction))
            {
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    completed.Add((reader.GetGuid(0), reader.GetGuid(1)));
                }
            }

            foreach (var (jobId, tenantId) in completed)
            {
                // The tenant row stays as status 'deleted' (doc 08 §4.1); sent outbox rows of the tenant are removed.
                // [D] So are its status events (D5-7), including the 'deleted' one the status trigger writes in this
                // transaction, and its location and profile events (D6-14): their consumers have nothing left to rebuild.
                await using var finalize = new NpgsqlCommand(
                    """
                    UPDATE tenancy.tenant_deletion_jobs SET status = 'completed', completed_at = now(), updated_at = now() WHERE id = @job;
                    UPDATE tenancy.tenants SET status = 'deleted', updated_at = now(), row_version = row_version + 1
                        WHERE id = @tenant AND status = 'deleting';
                    DELETE FROM tenancy.outbox WHERE tenant_id = @tenant
                        AND (published_at IS NOT NULL
                             OR type IN ('tenancy.tenant_status_changed', 'tenancy.location_changed', 'tenancy.tenant_profile_changed'));
                    """, connection, transaction);
                finalize.Parameters.AddWithValue("job", jobId);
                finalize.Parameters.AddWithValue("tenant", tenantId);
                await finalize.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                MenuXTelemetry.DeletionJobs.Add(1, new KeyValuePair<string, object?>("menux.event", "completed"));
                LogJobCompleted(logger, jobId, tenantId);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant deletion job {JobId} started for tenant {TenantId} ({ModuleCount} modules)")]
    private static partial void LogJobStarted(ILogger logger, Guid jobId, Guid tenantId, int moduleCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant deletion job {JobId} completed; tenant {TenantId} is deleted")]
    private static partial void LogJobCompleted(ILogger logger, Guid jobId, Guid tenantId);
}

/// <summary>Runs the supervisor on its interval in the worker.</summary>
public sealed partial class TenantDeletionSupervisorService(
    TenantDeletionSupervisor supervisor, IOptions<TenantDeletionOptions> options, ILogger<TenantDeletionSupervisorService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.SupervisorInterval);
        do
        {
            try
            {
                await supervisor.RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // The next interval retries; every step is idempotent.
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogPassFailed(logger, e);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Tenant deletion supervisor pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
