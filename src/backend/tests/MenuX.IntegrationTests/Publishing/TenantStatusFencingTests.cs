using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Tenant-status fencing (D5-7, slice 5a; protected test group 8, doc 10 §12.2): every status change from any
/// path increases <c>status_version</c> and writes one outbox row atomically; old, duplicate and out-of-order
/// status events never move <c>TENANTGUARD</c> back; a status change during a fenced commit waits and lands
/// after it; a non-active or unverifiable status never runs the commit (fail closed).
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class TenantStatusFencingTests(PostgresFixture db, LocalStackFixture localStack)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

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

    // ---------------------------------------------------------------- TENANTGUARD projection

    [Fact]
    public async Task Status_events_project_into_the_guard_and_old_or_duplicate_events_change_nothing()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        await DeliverAsync(worker, tenant);
        Assert.Equal(new TenantGuard(TenantGuardStore.Active, 1, TenantStatuses.Active), await GuardAsync(worker, tenant));

        await TestDb.SetTenantStatusAsync(db, tenant, TenantStatuses.Suspended);
        await DeliverAsync(worker, tenant);
        Assert.Equal(new TenantGuard(TenantGuardStore.Blocked, 2, TenantStatuses.Suspended), await GuardAsync(worker, tenant));

        // A redelivered old event (version 1) and a stale snapshot applied directly: both ignored.
        await SendStatusEventAsync(worker, tenant, TenantStatuses.Active, 1);
        await worker.DrainAsync(QueueNames.Events, maxPolls: 100);
        Assert.False(await InTenantAsync(worker, tenant, sp =>
            sp.GetRequiredService<TenantGuardStore>().ApplyAsync(new TenantStatusSnapshot(tenant, TenantStatuses.Active, 1), Ct)));
        Assert.Equal(new TenantGuard(TenantGuardStore.Blocked, 2, TenantStatuses.Suspended), await GuardAsync(worker, tenant));

        // Out of order: two changes, events delivered newest first; the guard ends at the latest status.
        await TestDb.SetTenantStatusAsync(db, tenant, TenantStatuses.Active);
        await TestDb.SetTenantStatusAsync(db, tenant, TenantStatuses.Suspended);
        await SendStatusEventAsync(worker, tenant, TenantStatuses.Suspended, 4);
        await worker.DrainAsync(QueueNames.Events, maxPolls: 100);
        await SendStatusEventAsync(worker, tenant, TenantStatuses.Active, 3);
        await worker.DrainAsync(QueueNames.Events, maxPolls: 100);
        Assert.Equal(new TenantGuard(TenantGuardStore.Blocked, 4, TenantStatuses.Suspended), await GuardAsync(worker, tenant));
        await DeliverAsync(worker, tenant); // the trigger's own rows for versions 3 and 4: still no change
        Assert.Equal(new TenantGuard(TenantGuardStore.Blocked, 4, TenantStatuses.Suspended), await GuardAsync(worker, tenant));
    }

    [Fact]
    public async Task A_late_event_never_recreates_the_guard_of_a_tenant_being_deleted()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString, TenantStatuses.Deleting);
        await DeliverAsync(worker, tenant);
        Assert.Null(await GuardAsync(worker, tenant));

        await Sql.ExecuteAsync(db.AdminConnectionString, "UPDATE tenancy.tenants SET status = 'deleted' WHERE id = @t", ("t", tenant));
        await DeliverAsync(worker, tenant);
        Assert.Null(await GuardAsync(worker, tenant));
    }

    [Fact]
    public async Task The_commit_guard_check_needs_ACTIVE_and_exactly_the_locked_version()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var v1 = new TenantStatusSnapshot(tenant, TenantStatuses.Active, 1);

        // Missing guard → the check fails; refreshed from the locked read → it passes.
        Assert.False(await CommitProbeAsync(worker, tenant, v1));
        Assert.True(await InTenantAsync(worker, tenant, sp => sp.GetRequiredService<TenantGuardStore>().ApplyAsync(v1, Ct)));
        Assert.True(await CommitProbeAsync(worker, tenant, v1));

        // Another version (the status changed since the read) or a blocked tenant → no commit.
        Assert.False(await CommitProbeAsync(worker, tenant, v1 with { StatusVersion = 2 }));
        await InTenantAsync(worker, tenant, sp =>
            sp.GetRequiredService<TenantGuardStore>().ApplyAsync(new TenantStatusSnapshot(tenant, TenantStatuses.Suspended, 2), Ct));
        Assert.False(await CommitProbeAsync(worker, tenant, v1 with { StatusVersion = 2 }));
    }

    [Fact]
    public async Task The_publishing_purge_deletes_the_guard_last()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        await InTenantAsync(worker, tenant, sp =>
            sp.GetRequiredService<TenantGuardStore>().ApplyAsync(new TenantStatusSnapshot(tenant, TenantStatuses.Active, 1), Ct));
        Assert.True(await CommitProbeAsync(worker, tenant, new TenantStatusSnapshot(tenant, TenantStatuses.Active, 1)));
        Assert.True(await CommitProbeAsync(worker, tenant, new TenantStatusSnapshot(tenant, TenantStatuses.Active, 1)));

        var purge = worker.Services.GetServices<ITenantDataPurge>().Single(p => p.ModuleKey == PublishingModule.PurgeModuleKey);
        Assert.Equal(2, await purge.PurgeAsync(tenant, Ct)); // the two probe items; the guard stays
        Assert.NotNull(await GuardAsync(worker, tenant));
        Assert.Equal(1, await purge.PurgeAsync(tenant, Ct)); // now the guard
        Assert.Null(await GuardAsync(worker, tenant));
        Assert.Equal(0, await purge.PurgeAsync(tenant, Ct));
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<TenantFenceResult<long>> FenceAsync(
        WorkerHarness worker, Guid tenant, Func<TenantStatusSnapshot, CancellationToken, Task<long>> action) =>
        await InTenantAsync(worker, tenant, sp => sp.GetRequiredService<ITenancyApi>().RunWhileTenantActiveAsync(tenant, action, Ct));

    /// <summary>A transaction shaped like the publish commit: the guard check plus one new item.</summary>
    private static Task<bool> CommitProbeAsync(WorkerHarness worker, Guid tenant, TenantStatusSnapshot locked) =>
        InTenantAsync(worker, tenant, async sp =>
        {
            var writer = sp.GetRequiredService<DynamoItemWriter>();
            var probe = writer.Create(
                PublishingTable.Name,
                new DynamoItemKey($"{DynamoKeys.TenantPartition(tenant)}#{DynamoKeys.Key("M", Guid.CreateVersion7().ToString("D"))}", "PROBE"),
                new Dictionary<string, AttributeValue>());
            try
            {
                await writer.TransactAsync([sp.GetRequiredService<TenantGuardStore>().ActiveCheck(locked), probe], cancellationToken: Ct);
                return true;
            }
            catch (TransactionCanceledException)
            {
                return false;
            }
        });

    private static Task<TenantGuard?> GuardAsync(WorkerHarness worker, Guid tenant) =>
        InTenantAsync(worker, tenant, sp => sp.GetRequiredService<TenantGuardStore>().GetAsync(Ct));

    private static async Task<T> InTenantAsync<T>(WorkerHarness worker, Guid tenant, Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = worker.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
        return await action(scope.ServiceProvider);
    }

    /// <summary>Relays the tenancy outbox until this tenant's status events are sent, then drains <c>events</c>.</summary>
    private async Task DeliverAsync(WorkerHarness worker, Guid tenant)
    {
        for (var pass = 0; pass < 50 && await UnsentAsync(tenant) > 0; pass++)
        {
            await worker.RelayAsync();
        }

        Assert.Equal(0L, await UnsentAsync(tenant));
        await worker.DrainAsync(QueueNames.Events, maxPolls: 100);
    }

    private static async Task SendStatusEventAsync(WorkerHarness worker, Guid tenant, string status, long version) =>
        await worker.Sqs.SendMessageAsync(new Amazon.SQS.Model.SendMessageRequest
        {
            QueueUrl = await worker.QueueUrlAsync(QueueNames.Events),
            MessageBody = JsonSerializer.Serialize(new TenantStatusChangedEvent(tenant, status, version), Json),
            MessageAttributes = new Dictionary<string, Amazon.SQS.Model.MessageAttributeValue>
            {
                [MessageAttributes.Type] = new() { DataType = "String", StringValue = TenancyEvents.TenantStatusChanged },
                [MessageAttributes.TenantId] = new() { DataType = "String", StringValue = tenant.ToString() },
                [MessageAttributes.MessageId] = new() { DataType = "String", StringValue = Guid.CreateVersion7().ToString() },
            },
        }, Ct);

    private Task<long> UnsentAsync(Guid tenant) => Sql.ScalarAsync<long>(db.AdminConnectionString,
        "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t AND type = 'tenancy.tenant_status_changed' AND published_at IS NULL", ("t", tenant));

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
