using System.Globalization;
using MenuX.Audit.Contracts;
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
/// Tenant deletion supervisor (doc 07 §7.3 steps 2, 4 and 5; TI-10). Runs as the
/// platform role. Each pass:
/// <list type="number">
/// <item>Start: a <c>pending_deletion</c> tenant whose grace period has ended becomes <c>deleting</c>; a job
/// and one module row per registered <see cref="ITenantDataPurge"/> are created, due after the quiet period.</item>
/// <item>Enqueue: for each due module row (new, failed, a check that is due, or left running by a crashed worker) a
/// <c>tenancy.purge_module</c> task is written to the outbox in the same transaction (the relay sends it to the
/// <c>tenancy</c> queue). Publishing goes first; the others wait until its first erase is finished.</item>
/// <item>Finalize: when all module rows are <c>done</c>, the platform audit event is written, the job completed, and
/// the tenant set to <c>deleted</c> with its names removed and its web address retired.</item>
/// </list>
/// </summary>
public sealed partial class TenantDeletionSupervisor(
    PlatformDataSource platform, IEnumerable<ITenantDataPurge> purges, IOptions<TenantDeletionOptions> options,
    IPlatformAuditLog audit, ILogger<TenantDeletionSupervisor> logger)
{
    public const string PurgeModuleMessageType = "tenancy.purge_module";

    private readonly string[] _modules = [.. purges.Select(p => p.ModuleKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private readonly string[] _first = [.. purges.Where(p => p.RunsFirst).Select(p => p.ModuleKey)];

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
                WHERE j.status = 'purging'
                  AND ((ms.status IN ('pending', 'failed', 'verifying') AND ms.next_attempt_at <= now())
                       OR (ms.status = 'running' AND ms.lease_until < now()
                           AND (ms.next_attempt_at IS NULL OR ms.next_attempt_at <= now())))
                  AND (ms.module = ANY (@first)
                       OR NOT EXISTS (SELECT 1 FROM tenancy.tenant_deletion_module_status f
                                      WHERE f.job_id = ms.job_id AND f.module = ANY (@first) AND f.verify_stage = 0))
                FOR UPDATE OF ms SKIP LOCKED
                """, connection, transaction))
            {
                select.Parameters.AddWithValue("first", _first);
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
                    SET status = CASE WHEN status = 'failed' THEN 'pending' ELSE status END,
                        next_attempt_at = now() + @requeue, updated_at = now()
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
        var jobs = new List<Guid>();
        await using (var select = platform.DataSource.CreateCommand(
            """
            SELECT j.id FROM tenancy.tenant_deletion_jobs j
            WHERE j.status = 'purging'
              AND NOT EXISTS (SELECT 1 FROM tenancy.tenant_deletion_module_status ms WHERE ms.job_id = j.id AND ms.status <> 'done')
            """))
        {
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                jobs.Add(reader.GetGuid(0));
            }
        }

        foreach (var job in jobs)
        {
            try
            {
                await FinalizeJobAsync(job, cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One business that can't be finished must not hold up the others; the next pass retries it.
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                MenuXTelemetry.PurgeModulesFailing.Add(1, new KeyValuePair<string, object?>(MenuXTelemetry.Keys.Module, "finalize"));
                LogFinalizeFailed(logger, e, job);
            }
        }
    }

    /// <summary>One transaction per business.</summary>
    private async Task FinalizeJobAsync(Guid job, CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            var completed = new List<(Guid JobId, Guid TenantId, DateTimeOffset RequestedAt, long Items)>();
            await using (var select = new NpgsqlCommand(
                """
                SELECT j.id, j.tenant_id, j.requested_at,
                       (SELECT coalesce(sum(ms.items_deleted), 0)::bigint FROM tenancy.tenant_deletion_module_status ms WHERE ms.job_id = j.id)
                FROM tenancy.tenant_deletion_jobs j
                WHERE j.id = @job AND j.status = 'purging'
                  AND NOT EXISTS (SELECT 1 FROM tenancy.tenant_deletion_module_status ms
                                  WHERE ms.job_id = j.id AND ms.status <> 'done')
                FOR UPDATE OF j SKIP LOCKED
                """, connection, transaction))
            {
                select.Parameters.AddWithValue("job", job);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    completed.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetInt64(3)));
                }
            }

            foreach (var (jobId, tenantId, requestedAt, items) in completed)
            {
                // Before the commit, under the job ID: if this pass dies here, the next one doesn't write it twice.
                await audit.RecordOnceAsync(jobId, new AuditEntry("tenant.deleted", "tenant", tenantId.ToString(), new Dictionary<string, string?>
                {
                    ["requestedAt"] = requestedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    ["itemsDeleted"] = items.ToString(CultureInfo.InvariantCulture),
                }), cancellationToken).ConfigureAwait(false);

                // The tenant row stays as status 'deleted' (doc 08 §4.1) without names, because a business name can be a
                // person's name. Its web address is retired as a hash, so no other business gets it. Sent outbox rows of the tenant are removed.
                // The new address contains ':', which no business can choose, so nobody can take it first and block this update.
                // [D] So are its status events (D5-7), including the 'deleted' one the status trigger writes in this
                // transaction, and its location and profile events (D6-14): their consumers have nothing left to rebuild.
                await using var finalize = new NpgsqlCommand(
                    """
                    UPDATE tenancy.tenant_deletion_jobs SET status = 'completed', completed_at = now(), updated_at = now() WHERE id = @job;
                    INSERT INTO tenancy.retired_slugs (slug_hash)
                        SELECT tenancy.slug_hash(slug::text) FROM tenancy.tenants WHERE id = @tenant AND status = 'deleting'
                        ON CONFLICT DO NOTHING;
                    UPDATE tenancy.tenants SET status = 'deleted', slug = 'deleted:' || id, legal_name = '', display_name = '',
                        suspended_reason = NULL, created_by = NULL, updated_at = now(), row_version = row_version + 1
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Tenant deletion job {JobId} could not be finished; the next pass tries again")]
    private static partial void LogFinalizeFailed(ILogger logger, Exception exception, Guid jobId);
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
