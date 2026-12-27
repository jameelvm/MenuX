using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing.Application;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Tenant-status fencing (D5-7, D5-13; slice 5a; protected test group 8, doc 10 §12.2): every status change from
/// any path increases <c>status_version</c> and writes one outbox row atomically; a status change during a fenced
/// commit waits and lands after it; a non-active or unverifiable status never runs the commit (fail closed);
/// a lock lost while the commit runs (session ended, hold-time limit) is detected, never mistaken for a failed
/// commit, and always leads to a tenant status re-check request.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class TenantStatusFencingTests(PostgresFixture db, LocalStackFixture localStack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------------------------------------------------------------- status_version trigger

    [Fact]
    public async Task Every_status_change_from_any_role_increases_the_version_and_writes_one_outbox_row()
    {
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        Assert.Equal(1L, await VersionAsync(tenant));
        Assert.Equal([(TenantStatuses.Active, 1L)], await StatusEventsAsync(tenant));

        // Not a status change: no new version, no event (other column; same status again).
        await Sql.ExecuteAsync(db.AdminConnectionString, "UPDATE tenancy.tenants SET display_name = 'Renamed' WHERE id = @t", ("t", tenant));
        await Sql.ExecuteAsync(db.AdminConnectionString, "UPDATE tenancy.tenants SET status = 'active' WHERE id = @t", ("t", tenant));
        Assert.Equal(1L, await VersionAsync(tenant));

        // Application role under RLS, platform role (supervisor path), superuser: each change counts once.
        await TestDb.SetTenantStatusAsync(db, tenant, TenantStatuses.Suspended);
        await Sql.ExecuteAsync(db.PlatformConnectionString, "UPDATE tenancy.tenants SET status = 'active' WHERE id = @t", ("t", tenant));
        await Sql.ExecuteAsync(db.AdminConnectionString, "UPDATE tenancy.tenants SET status = 'pending_deletion' WHERE id = @t", ("t", tenant));

        Assert.Equal(4L, await VersionAsync(tenant));
        Assert.Equal(
            [(TenantStatuses.Active, 1L), (TenantStatuses.Suspended, 2L), (TenantStatuses.Active, 3L), (TenantStatuses.PendingDeletion, 4L)],
            await StatusEventsAsync(tenant));
    }

    [Fact]
    public async Task The_version_cant_be_set_directly_and_a_rolled_back_change_leaves_no_event()
    {
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        await Sql.ExecuteAsync(db.AdminConnectionString, "UPDATE tenancy.tenants SET status_version = 99 WHERE id = @t", ("t", tenant));
        Assert.Equal(1L, await VersionAsync(tenant));

        await using (var connection = new NpgsqlConnection(db.AdminConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var tx = await connection.BeginTransactionAsync(Ct);
            await using var update = new NpgsqlCommand($"UPDATE tenancy.tenants SET status = 'suspended' WHERE id = '{tenant}'", connection, tx);
            await update.ExecuteNonQueryAsync(Ct);
            await tx.RollbackAsync(Ct);
        }

        Assert.Equal(1L, await VersionAsync(tenant));
        Assert.Single(await StatusEventsAsync(tenant));
    }

    // ---------------------------------------------------------------- RunWhileTenantActiveAsync

    [Fact]
    public async Task The_fence_runs_the_action_only_for_an_active_tenant()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var active = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var suspended = await Sql.CreateTenantAsync(db.AdminConnectionString, TenantStatuses.Suspended);

        var ran = 0;
        var ok = await FenceAsync(worker, active, (s, _) => { ran++; return Task.FromResult(s.StatusVersion); });
        Assert.Equal(TenantFenceOutcome.Completed, ok.Outcome);
        Assert.Equal(1L, ok.Value);

        var blocked = await FenceAsync(worker, suspended, (_, _) => { ran++; return Task.FromResult(0L); });
        Assert.Equal(TenantFenceOutcome.NotActive, blocked.Outcome);
        Assert.Equal(TenantStatuses.Suspended, blocked.Status!.Status);

        var missing = await FenceAsync(worker, Guid.CreateVersion7(), (_, _) => { ran++; return Task.FromResult(0L); });
        Assert.Equal(TenantFenceOutcome.NotActive, missing.Outcome);
        Assert.Equal(1, ran);
    }

    [Fact]
    public async Task A_suspension_during_the_fenced_action_waits_and_lands_after_it()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var fenced = FenceAsync(worker, tenant, async (s, _) =>
        {
            inside.SetResult();
            await release.Task;
            return s.StatusVersion;
        });
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // The deletion supervisor and admin paths update the row as the platform role: blocked by the share lock.
        var suspend = Sql.ExecuteAsync(db.PlatformConnectionString, "UPDATE tenancy.tenants SET status = 'suspended' WHERE id = @t", ("t", tenant));
        await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
        Assert.False(suspend.IsCompleted, "The status change must wait for the fenced commit.");
        Assert.Equal(1L, await VersionAsync(tenant));

        release.SetResult();
        var result = await fenced;
        await suspend.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(TenantFenceOutcome.Completed, result.Outcome);
        Assert.Equal(1L, result.Value); // the commit saw the version before the suspension
        Assert.Equal(2L, await VersionAsync(tenant)); // and the suspension landed after it, with its own event
        Assert.Equal((TenantStatuses.Suspended, 2L), (await StatusEventsAsync(tenant))[^1]);
    }

    [Fact]
    public async Task A_lock_timeout_or_an_unreachable_database_never_runs_the_action()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var ran = false;

        // A status change in progress holds the row lock longer than the fence's lock timeout.
        await using (var holder = new NpgsqlConnection(db.PlatformConnectionString))
        {
            await holder.OpenAsync(Ct);
            await using var tx = await holder.BeginTransactionAsync(Ct);
            await using (var lockRow = new NpgsqlCommand($"SELECT 1 FROM tenancy.tenants WHERE id = '{tenant}' FOR UPDATE", holder, tx))
            {
                await lockRow.ExecuteScalarAsync(Ct);
            }

            var timedOut = await FenceAsync(worker, tenant, (_, _) => { ran = true; return Task.FromResult(0L); });
            Assert.Equal(TenantFenceOutcome.Unverified, timedOut.Outcome);
            Assert.Equal("lock_timeout", timedOut.Reason);
            await tx.RollbackAsync(Ct);
        }

        await using var unreachable = await WorkerHarness.CreateAsync(db, localStack, settings: new Dictionary<string, string?>
        {
            ["ConnectionStrings:App"] = "Host=127.0.0.1;Port=1;Database=menux;Username=menux_app;Password=x;Timeout=2",
        });
        var unreadable = await FenceAsync(unreachable, tenant, (_, _) => { ran = true; return Task.FromResult(0L); });
        Assert.Equal(TenantFenceOutcome.Unverified, unreadable.Outcome);
        Assert.Equal("status_unreadable", unreadable.Reason);
        Assert.False(ran);
    }

    // ---------------------------------------------------------------- lock loss and hold-time limit (caller: TenantFencedCommit)

    [Fact]
    public async Task A_commit_finishing_after_lock_loss_and_a_suspension_reports_CommittedLockLost_and_requests_a_recheck()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var commitKey = ProbeKey(tenant);

        var result = await CommitAsync(worker, tenant, async (s, _) =>
        {
            await SuspendAfterKillingTheFenceSessionAsync(tenant);
            await WriteProbeAsync(worker, tenant, commitKey); // the DynamoDB commit lands AFTER the suspension
            return s.StatusVersion;
        });

        Assert.Equal(FencedCommitOutcome.CommittedLockLost, result.Outcome);
        Assert.Equal("session_lost", result.Reason);
        Assert.Equal(1L, result.Value); // the commit's own result is kept: lock loss is not a commit failure
        Assert.True(await ProbeExistsAsync(commitKey)); // and the commit really took effect
        Assert.True(result.RecheckRequested);
        Assert.Equal([(TenantStatuses.Suspended, 2L, TenantFencedCommit.RecheckReason)], await RecheckEventsAsync(tenant));
    }

    [Fact]
    public async Task A_failing_commit_after_lock_loss_is_reported_as_uncertain_and_requests_a_recheck()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);

        var uncertain = await Assert.ThrowsAsync<FencedCommitUncertainException>(() => CommitAsync(worker, tenant, async (_, _) =>
        {
            await SuspendAfterKillingTheFenceSessionAsync(tenant);
            throw new TimeoutException("DynamoDB commit timed out (outcome unknown)");
        }));

        Assert.IsType<TimeoutException>(uncertain.InnerException);
        Assert.Equal("session_lost", uncertain.Reason);
        Assert.True(uncertain.RecheckRequested);
        Assert.Equal([(TenantStatuses.Suspended, 2L, TenantFencedCommit.RecheckReason)], await RecheckEventsAsync(tenant));
    }

    [Fact]
    public async Task With_the_lock_held_a_commit_is_Committed_and_a_commit_error_propagates_without_a_recheck()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);

        var ok = await CommitAsync(worker, tenant, (s, _) => Task.FromResult(s.StatusVersion));
        Assert.Equal(FencedCommitOutcome.Committed, ok.Outcome);
        Assert.False(ok.RecheckRequested);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CommitAsync(worker, tenant, (_, _) => Task.FromException<long>(new InvalidOperationException("conditional check failed"))));
        Assert.Empty(await RecheckEventsAsync(tenant));
    }

    [Fact]
    public async Task The_hold_time_limit_releases_the_lock_so_a_suspension_waits_at_most_that_long()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, settings: new Dictionary<string, string?>
        {
            ["TenantFence:MaxHoldTime"] = "00:00:01",
        });
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var waited = TimeSpan.Zero;

        var result = await CommitAsync(worker, tenant, async (s, ct) =>
        {
            // A stuck commit: the suspension blocks on the lock until the server ends the idle session (1 s).
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Sql.ExecuteAsync(db.PlatformConnectionString, "UPDATE tenancy.tenants SET status = 'suspended' WHERE id = @t", ("t", tenant))
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            waited = clock.Elapsed;
            return s.StatusVersion;
        });

        Assert.InRange(waited, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5));
        Assert.Equal(FencedCommitOutcome.CommittedLockLost, result.Outcome);
        Assert.Equal("hold_time_exceeded", result.Reason);
        Assert.Equal([(TenantStatuses.Suspended, 2L, TenantFencedCommit.RecheckReason)], await RecheckEventsAsync(tenant));
    }

    [Fact]
    public async Task If_the_recheck_cant_be_written_the_caller_is_told_so()
    {
        var tenant = Guid.CreateVersion7();
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, services =>
            services.AddScoped<ITenancyApi>(_ => new LockLostTenancy()));

        var result = await CommitAsync(worker, tenant, (_, _) => Task.FromResult(7L));
        Assert.Equal(FencedCommitOutcome.CommittedLockLost, result.Outcome);
        Assert.Equal(7L, result.Value);
        Assert.False(result.RecheckRequested); // the job must stay open and retry (slice 5c)
    }

    /// <summary>A fence that always loses its lock, and a database that refuses the re-check.</summary>
    private sealed class LockLostTenancy : ITenancyApi
    {
        public async Task<TenantFenceResult<T>> RunWhileTenantActiveAsync<T>(
            Guid tenantId, Func<TenantStatusSnapshot, CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
        {
            var status = new TenantStatusSnapshot(tenantId, TenantStatuses.Active, 1);
            return new(TenantFenceOutcome.CompletedLockLost, status, await action(status, cancellationToken), "session_lost");
        }

        public Task<Guid?> RequestTenantStatusRecheckAsync(Guid tenantId, string reason, CancellationToken cancellationToken = default) =>
            throw new NpgsqlException("database unavailable");

        public Task<string?> GetBusinessNameAsync(Guid tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<TenantState?> GetTenantStateAsync(Guid tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<TenantStatusSnapshot?> GetTenantStatusAsync(Guid tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> LocationsBelongToTenantAsync(IReadOnlyCollection<Guid> locationIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<TenantProfile?> GetCurrentTenantProfileAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> ListTenantLocationIdsAsync(Guid tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LocationRoute?> GetLocationRouteAsync(Guid tenantId, Guid locationId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PublicLocationState?> GetPublicLocationStateAsync(Guid tenantId, Guid locationId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<PublicLocationEntry>> ListPublicLocationStatesAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TenantStatusSnapshot>> ListTenantsForReconcilerAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<TenantStatusSnapshot>> ListTenantsForTakedownAsync(DateTimeOffset changedSince, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<TenantFenceResult<long>> FenceAsync(
        WorkerHarness worker, Guid tenant, Func<TenantStatusSnapshot, CancellationToken, Task<long>> action) =>
        await InTenantAsync(worker, tenant, sp => sp.GetRequiredService<ITenancyApi>().RunWhileTenantActiveAsync(tenant, action, Ct));

    private static Task<FencedCommitResult<long>> CommitAsync(
        WorkerHarness worker, Guid tenant, Func<TenantStatusSnapshot, CancellationToken, Task<long>> commit) =>
        InTenantAsync(worker, tenant, sp => sp.GetRequiredService<TenantFencedCommit>().RunAsync(tenant, commit, Ct));

    /// <summary>
    /// Inside the fenced action: a suspension blocks on the share lock; then the fence's session is terminated
    /// (worker crash / database restart), so the suspension commits while the action is still running.
    /// </summary>
    private async Task SuspendAfterKillingTheFenceSessionAsync(Guid tenant)
    {
        var pid = await Sql.ScalarAsync<int>(db.AdminConnectionString,
            "SELECT pid FROM pg_stat_activity WHERE usename = 'menux_app' AND state = 'idle in transaction' AND query LIKE '%FOR SHARE%' LIMIT 1");
        var suspension = Sql.ExecuteAsync(db.PlatformConnectionString, "UPDATE tenancy.tenants SET status = 'suspended' WHERE id = @t", ("t", tenant));
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        Assert.False(suspension.IsCompleted, "The suspension must wait while the lock is held.");
        Assert.True(await Sql.ScalarAsync<bool>(db.AdminConnectionString, "SELECT pg_terminate_backend(@p)", ("p", pid)));
        await suspension.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(2L, await VersionAsync(tenant));
    }

    private static DynamoItemKey ProbeKey(Guid tenant) =>
        new($"{DynamoKeys.TenantPartition(tenant)}#{DynamoKeys.Key("M", Guid.CreateVersion7().ToString("D"))}", "CURRENT");

    private static Task<bool> WriteProbeAsync(WorkerHarness worker, Guid tenant, DynamoItemKey key) =>
        InTenantAsync(worker, tenant, async sp =>
        {
            var writer = sp.GetRequiredService<DynamoItemWriter>();
            await writer.ExecuteAsync(writer.Create(PublishingTable.Name, key, new Dictionary<string, AttributeValue> { ["status"] = new("LIVE") }), Ct);
            return true;
        });

    private static async Task<bool> ProbeExistsAsync(DynamoItemKey key)
    {
        var response = await Dynamo.DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = Dynamo.DynamoDbFixture.Table(PublishingTable.Name),
            Key = new Dictionary<string, AttributeValue> { [DynamoKeys.Pk] = new(key.Pk), [DynamoKeys.Sk] = new(key.Sk) },
            ConsistentRead = true,
        }, Ct);
        return response.Item is { Count: > 0 };
    }

    private async Task<List<(string Status, long Version, string Reason)>> RecheckEventsAsync(Guid tenant)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT payload->>'status', (payload->>'statusVersion')::bigint, payload->>'recheckReason' FROM tenancy.outbox
            WHERE tenant_id = @t AND type = 'tenancy.tenant_status_changed' AND payload->>'recheckReason' IS NOT NULL
            ORDER BY id
            """, connection);
        command.Parameters.AddWithValue("t", tenant);
        var events = new List<(string, long, string)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            events.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
        }

        return events;
    }

    private static async Task<T> InTenantAsync<T>(WorkerHarness worker, Guid tenant, Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = worker.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
        return await action(scope.ServiceProvider);
    }

    private Task<long> VersionAsync(Guid tenant) =>
        Sql.ScalarAsync<long>(db.AdminConnectionString, "SELECT status_version FROM tenancy.tenants WHERE id = @t", ("t", tenant));

    private async Task<List<(string Status, long Version)>> StatusEventsAsync(Guid tenant)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT payload->>'status', (payload->>'statusVersion')::bigint FROM tenancy.outbox
            WHERE tenant_id = @t AND type = 'tenancy.tenant_status_changed' AND queue = 'events'
            ORDER BY (payload->>'statusVersion')::bigint
            """, connection);
        command.Parameters.AddWithValue("t", tenant);
        var events = new List<(string, long)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            events.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return events;
    }
}
