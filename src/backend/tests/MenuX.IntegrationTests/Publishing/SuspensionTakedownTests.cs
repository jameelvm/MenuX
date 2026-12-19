using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing.Application;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Suspension takedown (doc 04 §4.1; D5-13, D5-17). The five protected tests (doc 10 §12.2 item 8): (1) a DynamoDB
/// publish commit completing after PostgreSQL lock loss and after the suspension; (2) a delayed commit not leaving a
/// suspended menu publicly available; (3) a delayed or duplicate suspension event; (4) the builder writing
/// "unavailable"; (5) reconciler recovery when the takedown event is missed or its messages ended in the DLQ. All five must pass before production
/// publishing may be enabled, which stays the product owner's decision.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class SuspensionTakedownTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WorkerHarness Worker => host.Worker;

    [Fact]
    public async Task T1_a_commit_that_lands_after_lock_loss_and_after_the_suspension_is_taken_down()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown, w.Airport);
        var job = await RequestAsync(w, menu.Id);
        await Worker.RelayUntilSentAsync(w.Tenant); // older tenancy events (creation) out of the way
        await Worker.DrainAsync(QueueNames.Events);

        // Inside the fence, just before DynamoDB applies the commit: the fence's PostgreSQL session dies, so the
        // waiting suspension commits first; then the DynamoDB transaction applies.
        host.Commit.BeforeApply = () => SuspendAfterKillingTheFenceSessionAsync(w.Tenant);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);

        // The commit is reported as done (never as "not committed"), after the suspension.
        Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, job.JobId)).Status);
        Assert.Equal("LIVE", (await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT"))!["status"].S);
        Assert.Equal((TenantStatuses.Suspended, 2L), await StatusAsync(w.Tenant));
        Assert.Equal(1L, await Sql.ScalarAsync<long>(db.AdminConnectionString,
            "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t AND payload->>'recheckReason' = @r",
            ("t", w.Tenant), ("r", TenantFencedCommit.RecheckReason)));

        // The suspension event and the re-check reach the takedown handler: every location is marked dirty.
        await Worker.RelayUntilSentAsync(w.Tenant);
        await Worker.DrainAsync(QueueNames.Events);
        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            var manifest = (await ItemAsync(LocationPk(w.Tenant, location), "MANIFEST"))!;
            Assert.True(manifest["dirty"].BOOL);
            Assert.True(long.Parse(manifest["dirtyVersion"].N, System.Globalization.CultureInfo.InvariantCulture) >= 2); // suspension + re-check
            Assert.Equal("WORK#MANIFEST", manifest["GSI2PK"].S);
        }

        // Nothing public besides the content-addressed snapshot: no manifest was built yet (test 2 goes on from here).
        var objects = (await LocalStackFixture.Current.S3.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = LocalStackFixture.S3Options.BucketName(PublishingTable.PublicDataBucket),
            Prefix = SnapshotStorage.TenantPrefix(w.Tenant),
        }, Ct)).S3Objects ?? [];
        Assert.All(objects, o => Assert.StartsWith(SnapshotStorage.TenantPrefix(w.Tenant) + "snapshots/", o.Key, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T2_a_delayed_commit_does_not_leave_the_menu_of_a_suspended_business_publicly_available(bool takenDownBeforeTheCommit)
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown, w.Airport);
        await RequestAsync(w, menu.Id);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal("available", (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Status); // publish 1 is public

        AssertStatus(System.Net.HttpStatusCode.OK, await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/sections/{menu.Section1}/items/{menu.Item1}/sold-out",
            w.Tenant, new { soldOut = true, draftVersion = await DraftVersionAsync(w, menu.Id) }));
        var job = await RequestAsync(w, menu.Id);
        host.Commit.BeforeApply = async () =>
        {
            await SuspendAfterKillingTheFenceSessionAsync(w.Tenant);
            if (takenDownBeforeTheCommit)
            {
                // The worst case for the takedown: it has completely finished when the delayed commit lands.
                await DeliverStatusEventAsync(w.Tenant, new TenantStatusChangedEvent(w.Tenant, TenantStatuses.Suspended, 2));
                var lab = new ManifestLab(Worker, db);
                foreach (var location in new[] { w.Downtown, w.Airport })
                {
                    Assert.Null(await lab.Builder(w.Tenant, location, new ManualClock()).FinishAsync());
                    Assert.Equal("unavailable", (await ManifestLab.FileAsync(w.Tenant, location))!.Status);
                }
            }
        };
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal("2", (await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT"))!["publishNumber"].N); // it did commit, while suspended

        await SettleAsync(Worker, w.Tenant);

        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            await AssertUnavailableAsync(w.Tenant, location);
        }

        // LIVE means "the manifests are up to date", not "guests can see the menu" (D5-19). Read from the item: the
        // API refuses a suspended tenant's members.
        Assert.Equal(JobStatuses.Live, (await ItemAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{job.JobId:D}"))!["status"].S);
    }

    [Fact]
    public async Task T4_the_builder_writes_unavailable_for_a_suspended_tenant_and_the_menus_again_after_reactivation()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var other = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown, w.Airport);
        var otherMenu = await MenuAsync(other, other.Downtown);
        await RequestAsync(w, menu.Id);
        await RequestAsync(other, otherMenu.Id);
        await SettleAsync(Worker, w.Tenant);
        await SettleAsync(Worker, other.Tenant);
        Assert.Equal((menu.Id, 1L), (await ManifestLab.FileAsync(w.Tenant, w.Airport))!.Menus.Single());
        var otherFile = (await ManifestLab.FileAsync(other.Tenant, other.Downtown))!;
        Assert.Equal("available", otherFile.Status);

        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        await SettleAsync(Worker, w.Tenant);
        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            await AssertUnavailableAsync(w.Tenant, location);
        }

        // The other business is untouched, and nothing published was changed.
        Assert.Equal(otherFile.ETag, (await ManifestLab.FileAsync(other.Tenant, other.Downtown))!.ETag);
        Assert.Equal("LIVE", (await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT"))!["status"].S);
        Assert.Equal(0, await Worker.Services.GetRequiredService<TakedownReconciler>().RunOnceAsync(t => t == w.Tenant, Ct));

        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal((menu.Id, 1L), (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Menus.Single());
    }

    [Fact]
    public async Task T3_delayed_duplicate_and_out_of_order_status_events_only_mark_manifests()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown, w.Airport);
        var job = await RequestAsync(w, menu.Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);   // version 2
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);      // version 3
        var publication = PublicationState(await ItemsAsync(w.Tenant), w.Tenant);

        // The reactivation arrives first, then the stale suspension, then the suspension again.
        var reactivated = new TenantStatusChangedEvent(w.Tenant, TenantStatuses.Active, 3);
        var suspended = new TenantStatusChangedEvent(w.Tenant, TenantStatuses.Suspended, 2);
        foreach (var payload in new[] { reactivated, suspended, suspended })
        {
            await DeliverStatusEventAsync(w.Tenant, payload);
        }

        // Each delivery only added one rebuild per location; the payload's status is never acted on (the builder
        // reads PostgreSQL), and nothing published changed.
        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            var manifest = (await ItemAsync(LocationPk(w.Tenant, location), "MANIFEST"))!;
            Assert.Equal(("3", true), (manifest["dirtyVersion"].N, manifest["dirty"].BOOL == true));
        }

        Assert.Equal(publication, PublicationState(await ItemsAsync(w.Tenant), w.Tenant));
        var dirtyMessages = (await ItemsAsync(w.Tenant)).Values.Count(i => i.TryGetValue("type", out var t) && t.S == PublishingStore.MessageManifestDirty);
        Assert.Equal(6, dirtyMessages); // one ManifestDirty per marking, for the builder

        // A tenant being deleted is never marked (a marking must not re-create items after the purge).
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.PendingDeletion);
        await Sql.ExecuteAsync(db.PlatformConnectionString, "UPDATE tenancy.tenants SET status = 'deleting' WHERE id = @t", ("t", w.Tenant));
        await DeliverStatusEventAsync(w.Tenant, new TenantStatusChangedEvent(w.Tenant, TenantStatuses.Deleting, 5));
        Assert.Equal("3", (await ItemAsync(LocationPk(w.Tenant, w.Downtown), "MANIFEST"))!["dirtyVersion"].N);
    }

    [Fact]
    public async Task T5_the_reconciler_marks_locations_when_the_takedown_event_was_missed()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown, w.Airport);
        await RunJobAsync(Worker, w.Tenant, menu.Id, (await RequestAsync(w, menu.Id)).JobId);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        await Sql.ExecuteAsync(db.AdminConnectionString, "DELETE FROM tenancy.outbox WHERE tenant_id = @t", ("t", w.Tenant)); // the event is lost
        var reconciler = Worker.Services.GetRequiredService<TakedownReconciler>();
        var mine = (Guid t) => t == w.Tenant;

        // Never built for the current status: every location is marked.
        Assert.Equal(2, await reconciler.RunOnceAsync(mine, Ct));
        Assert.True((await ItemAsync(LocationPk(w.Tenant, w.Downtown), "MANIFEST"))!["dirty"].BOOL);

        // Already dirty: not marked again (idempotent).
        Assert.Equal(0, await reconciler.RunOnceAsync(mine, Ct));

        // Built for the current status_version: nothing to do. Built for an older one: marked.
        var (_, version) = await StatusAsync(w.Tenant);
        await BuiltAsync(w.Tenant, w.Downtown, version);
        await BuiltAsync(w.Tenant, w.Airport, version - 1);
        Assert.Equal(1, await reconciler.RunOnceAsync(mine, Ct));
        Assert.False((await ItemAsync(LocationPk(w.Tenant, w.Downtown), "MANIFEST"))!["dirty"].BOOL);
        Assert.True((await ItemAsync(LocationPk(w.Tenant, w.Airport), "MANIFEST"))!["dirty"].BOOL);

        // An active tenant whose status last changed more than 7 days ago isn't checked.
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);
        await Sql.ExecuteAsync(db.AdminConnectionString,
            "ALTER TABLE tenancy.tenants DISABLE TRIGGER tenants_status_version; " +
            "UPDATE tenancy.tenants SET status_changed_at = now() - interval '8 days' WHERE id = @t; " +
            "ALTER TABLE tenancy.tenants ENABLE TRIGGER tenants_status_version;", ("t", w.Tenant));
        await BuiltAsync(w.Tenant, w.Downtown, 0);
        Assert.DoesNotContain(w.Tenant, (await Tenancy().ListTenantsForTakedownAsync(host.Clock.GetUtcNow() - TakedownReconciler.Window, Ct)).Select(t => t.TenantId));
        Assert.Equal(0, await reconciler.RunOnceAsync(mine, Ct));
    }

    /// <summary>
    /// Test 5, second half: the event arrived and the locations were marked, but S3 failed until their messages ended
    /// in the DLQ. They stay dirty, so the "missing or older" rule skips them; the reconciler must retry them.
    /// </summary>
    [Fact]
    public async Task T5_the_reconciler_retries_a_takedown_whose_messages_ended_in_the_DLQ()
    {
        host.Reset();
        var puts = new PutFaults();
        var clock = new TestClock();
        await using var worker = await WorkerHarness.CreateAsync(db, LocalStackFixture.Current, services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddScoped(sp => new ManifestStorage(S3PutProxy.Wrap(sp.GetRequiredService<IAmazonS3>(), puts), sp.GetRequiredService<IOptions<S3Options>>()));
        });
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown, w.Airport);
        await RequestAsync(w, menu.Id);
        await SettleAsync(worker, w.Tenant);
        var locations = new[] { w.Downtown, w.Airport };
        var reconciler = worker.Services.GetRequiredService<TakedownReconciler>();
        var mine = (Guid t) => t == w.Tenant;

        var outage = new AmazonS3Exception("S3 is down.") { StatusCode = System.Net.HttpStatusCode.ServiceUnavailable };
        puts.Refuse = (outage, int.MaxValue);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        await SettleAsync(worker, w.Tenant);
        await AssertStuckAsync(expectedMessages: 1);
        var generations = await GenerationsAsync();

        // Not stuck for 15 minutes yet: the message's own retries come first.
        clock.Advance(TakedownReconciler.StuckAfter - TimeSpan.FromMinutes(1));
        Assert.Equal(0, await reconciler.RunOnceAsync(mine, Ct));

        // Still down after 15 minutes: one new message per location, which ends in the DLQ as well. The next sweeps
        // add none until another 15 minutes have passed.
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(2, await reconciler.RunOnceAsync(mine, Ct));
        Assert.Equal(0, await reconciler.RunOnceAsync(mine, Ct));
        await SettleAsync(worker, w.Tenant);
        await AssertStuckAsync(expectedMessages: 2);
        Assert.Equal(0, await reconciler.RunOnceAsync(mine, Ct));

        // S3 is back. A location with a working builder is left alone until that lease has ended.
        puts.Refuse = null;
        clock.Advance(TakedownReconciler.StuckAfter + TimeSpan.FromMinutes(1));
        await SetAsync(LocationPk(w.Tenant, w.Airport), "MANIFEST", "buildLeaseOwner", new AttributeValue("another-builder"));
        await SetAsync(LocationPk(w.Tenant, w.Airport), "MANIFEST", "buildLeaseUntil", N(clock.GetUtcNow().AddSeconds(60).ToUnixTimeMilliseconds()));
        Assert.Equal(1, await reconciler.RunOnceAsync(mine, Ct));
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(1, await reconciler.RunOnceAsync(mine, Ct));
        Assert.Equal(generations, await GenerationsAsync()); // only retried: no new generation, the mark time is kept

        await SettleAsync(worker, w.Tenant);
        foreach (var location in locations)
        {
            await AssertUnavailableAsync(w.Tenant, location);
        }

        clock.Advance(TakedownReconciler.StuckAfter * 2);
        Assert.Equal(0, await reconciler.RunOnceAsync(mine, Ct));

        // The old menu is still public, the location is dirty without a lease, and every message is in the DLQ.
        async Task AssertStuckAsync(int expectedMessages)
        {
            var deadLetters = await worker.DeadLetterUrlAsync(QueueNames.Publishing);
            var dead = await worker.CountAsync(deadLetters);
            Assert.Equal(expectedMessages * locations.Length, dead.Visible + dead.InFlight); // this worker has its own queues
            foreach (var location in locations)
            {
                Assert.Equal("available", (await ManifestLab.FileAsync(w.Tenant, location))!.Status);
                var manifest = (await ItemAsync(LocationPk(w.Tenant, location), "MANIFEST"))!;
                Assert.True(manifest["dirty"].BOOL);
                Assert.False(manifest.ContainsKey("buildLeaseOwner"));
            }
        }

        async Task<List<string>> GenerationsAsync()
        {
            var found = new List<string>();
            foreach (var location in locations)
            {
                var manifest = (await ItemAsync(LocationPk(w.Tenant, location), "MANIFEST"))!;
                found.Add($"{manifest["dirtyVersion"].N} {manifest["GSI2SK"].S}");
            }

            return found;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the deletion starts after the sweep listed the tenant: only the re-read of the status stops it
    public async Task The_reconciler_does_not_retry_stuck_locations_of_a_business_being_deleted(bool startsDuringTheSweep)
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        await DeliverStatusEventAsync(w.Tenant, new TenantStatusChangedEvent(w.Tenant, TenantStatuses.Active, 1)); // both locations dirty
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.PendingDeletion);
        host.Clock.Advance(TakedownReconciler.StuckAfter * 2);
        var startDeletion = () => Sql.ExecuteAsync(db.PlatformConnectionString, "UPDATE tenancy.tenants SET status = 'deleting' WHERE id = @t", ("t", w.Tenant));
        if (startsDuringTheSweep)
        {
            host.Tenancy.AfterTakedownListing = startDeletion;
        }
        else
        {
            await startDeletion();
        }

        Assert.Equal(0, await Worker.Services.GetRequiredService<TakedownReconciler>().RunOnceAsync(t => t == w.Tenant, Ct));

        Assert.Single(await ManifestLab.MessagesAsync(w.Tenant, w.Downtown)); // only the marking's own message
    }

    [Fact]
    public async Task The_status_trigger_records_when_the_status_changed_and_callers_cant_set_it()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var created = await Sql.ScalarAsync<DateTime>(db.AdminConnectionString, "SELECT status_changed_at FROM tenancy.tenants WHERE id = @t", ("t", w.Tenant));
        await Sql.ExecuteAsync(db.PlatformConnectionString, "UPDATE tenancy.tenants SET status_changed_at = now() - interval '30 days' WHERE id = @t", ("t", w.Tenant));
        Assert.Equal(created, await Sql.ScalarAsync<DateTime>(db.AdminConnectionString, "SELECT status_changed_at FROM tenancy.tenants WHERE id = @t", ("t", w.Tenant)));

        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        Assert.True(await Sql.ScalarAsync<DateTime>(db.AdminConnectionString, "SELECT status_changed_at FROM tenancy.tenants WHERE id = @t", ("t", w.Tenant)) > created);
        Assert.Contains(w.Tenant, (await Tenancy().ListTenantsForTakedownAsync(DateTimeOffset.UtcNow.AddDays(-1), Ct)).Select(t => t.TenantId));
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    /// <summary>The public file says only "unavailable" — no menu, no reason — and was built for the current status.</summary>
    private async Task AssertUnavailableAsync(Guid tenant, Guid location)
    {
        var file = (await ManifestLab.FileAsync(tenant, location))!;
        Assert.Equal("unavailable", file.Status);
        Assert.Equal(["generation", "schemaVersion", "status"], file.Json.Select(p => p.Key).Order(StringComparer.Ordinal));
        var manifest = (await ItemAsync(LocationPk(tenant, location), "MANIFEST"))!;
        Assert.False(manifest["dirty"].BOOL);
        Assert.Equal((await StatusAsync(tenant)).Version.ToString(System.Globalization.CultureInfo.InvariantCulture), manifest["builtStatusVersion"].N);
    }

    private ITenancyApi Tenancy() => Worker.Services.CreateScope().ServiceProvider.GetRequiredService<ITenancyApi>();

    private async Task<(string Status, long Version)> StatusAsync(Guid tenant) =>
        (await Sql.ScalarAsync<string>(db.AdminConnectionString, "SELECT status FROM tenancy.tenants WHERE id = @t", ("t", tenant)),
         await Sql.ScalarAsync<long>(db.AdminConnectionString, "SELECT status_version FROM tenancy.tenants WHERE id = @t", ("t", tenant)));

    /// <summary>As the builder does at its clear: built for <paramref name="statusVersion"/>, not dirty (raw test write).</summary>
    private static async Task BuiltAsync(Guid tenant, Guid location, long statusVersion)
    {
        await SetAsync(LocationPk(tenant, location), "MANIFEST", "dirty", new AttributeValue { BOOL = false });
        await SetAsync(LocationPk(tenant, location), "MANIFEST", "builtStatusVersion", N(statusVersion));
    }

    private async Task DeliverStatusEventAsync(Guid tenant, TenantStatusChangedEvent payload)
    {
        var registration = Worker.Services.GetRequiredService<MessageHandlerRegistry>()
            .For(QueueNames.Events, TenancyEvents.TenantStatusChanged).Single(r => r.HandlerType.Namespace == typeof(TakedownReconciler).Namespace);
        Assert.Equal(TenantRequirement.AnyStatus, registration.TenantRequirement);
        var scope = Worker.Services.CreateAsyncScope();
        await using (scope)
        {
            scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
            var handler = (IMessageHandler)scope.ServiceProvider.GetRequiredService(registration.HandlerType);
            await handler.HandleAsync(new InboundMessage(
                Guid.NewGuid(), QueueNames.Events, TenancyEvents.TenantStatusChanged, tenant, JsonSerializer.Serialize(payload, Json), 1), Ct);
        }
    }

    /// <summary>CURRENT, VER# and PUB# items of the tenant, serialized: what is published.</summary>
    private static string PublicationState(Dictionary<string, Dictionary<string, AttributeValue>> items, Guid tenant) =>
        string.Join('\n', items
            .Where(i => i.Key.EndsWith("|CURRENT", StringComparison.Ordinal) || i.Key.Contains("|VER#", StringComparison.Ordinal) || i.Key.Contains("|PUB#", StringComparison.Ordinal))
            .OrderBy(i => i.Key, StringComparer.Ordinal)
            .Select(i => i.Key + ":" + string.Join(';', i.Value.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={a.Value.S ?? a.Value.N}"))));

    /// <summary>
    /// Called inside the fence: a suspension blocks on the share lock; then the fence's session is terminated, so
    /// the suspension commits while the commit (DynamoDB) is still to come (as in slice 5a's fencing tests).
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
    }
}
