using System.Globalization;
using System.Net;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Reconciliation;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.IntegrationTests.Worker;
using MenuX.Menus.Application;
using MenuX.Publishing.Application;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Slice 6c (doc 13 §1i D6-12…D6-15): reactivation marks every menu (protected group 4, publish consistency),
/// location and business-profile changes rebuild the public manifests and the scheduled reconciler repairs what didn't
/// happen on its own (group 5, recovery; group 8, manifest builds). Every test uses its own business and checks a
/// second business stays untouched where it matters (group 1).
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class ReactivationAndReconcilerTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WorkerHarness Worker => host.Worker;

    // ---------------------------------------------------------------- reactivation (D6-12, D6-13)

    [Fact]
    public async Task Reactivation_marks_every_menu_of_the_business_and_changes_nothing_else()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var other = await WorldAsync(db, host.Api);
        var lunch = await MenuAsync(w, w.Downtown);
        var dinner = await MenuAsync(w, w.Airport);
        var otherMenu = await MenuAsync(other, other.Downtown);
        foreach (var (world, menu) in new[] { (w, lunch.Id), (w, dinner.Id), (other, otherMenu.Id) })
        {
            await RequestAsync(world, menu);
        }

        await SettleAsync(Worker, w.Tenant);
        await SettleAsync(Worker, other.Tenant);
        var before = new[] { await HeaderAsync(w.Tenant, lunch.Id), await HeaderAsync(w.Tenant, dinner.Id) };
        Assert.All(before, h => Assert.False(h.Flag));

        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);
        await SettleAsync(Worker, w.Tenant);

        // Every menu is marked; only the flag changed (no draftVersion, changeSeq or publicationRevision).
        foreach (var (menu, old) in new[] { lunch.Id, dinner.Id }.Zip(before))
        {
            Assert.Equal(old with { Flag = true }, await HeaderAsync(w.Tenant, menu));
        }

        Assert.Equal(3L, await ReactivationRecordAsync(w.Tenant));
        Assert.False((await HeaderAsync(other.Tenant, otherMenu.Id)).Flag); // the other business is untouched
        Assert.Null(await ReactivationRecordAsync(other.Tenant));

        // Publishing again clears it as usual (UNCHANGED: the content didn't change).
        await RequestAsync(w, lunch.Id);
        await SettleAsync(Worker, w.Tenant);
        Assert.False((await HeaderAsync(w.Tenant, lunch.Id)).Flag);
        Assert.True((await HeaderAsync(w.Tenant, dinner.Id)).Flag);
    }

    [Fact]
    public async Task Repeated_active_updates_rechecks_and_duplicate_events_mark_nothing_and_a_new_business_is_not_reactivated()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown);
        await RequestAsync(w, menu.Id);
        await SettleAsync(Worker, w.Tenant);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);
        await SettleAsync(Worker, w.Tenant);
        Assert.True((await HeaderAsync(w.Tenant, menu.Id)).Flag);
        await SetFlagAsync(w.Tenant, menu.Id, false); // as after a publish

        // An "active" update that doesn't change the status writes no event and no version.
        var events = await StatusEventsAsync(w.Tenant);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);
        Assert.Equal(events, await StatusEventsAsync(w.Tenant));

        // A re-check, and the reactivation event delivered twice more: the record says it was handled.
        await Tenancy().RequestTenantStatusRecheckAsync(w.Tenant, "test_recheck", Ct);
        await SettleAsync(Worker, w.Tenant);
        for (var i = 0; i < 2; i++)
        {
            await DeliverToMenusAsync(w.Tenant, new TenantStatusChangedEvent(w.Tenant, TenantStatuses.Active, 3));
        }

        Assert.False((await HeaderAsync(w.Tenant, menu.Id)).Flag);
        Assert.Equal(0, await Reactivations().RunOnceAsync(t => t == w.Tenant, Ct));

        // Not a reactivation: pending → active (a new business). A cancelled deletion is one (D6-12, Q1).
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Pending);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);
        await SettleAsync(Worker, w.Tenant);
        Assert.False((await HeaderAsync(w.Tenant, menu.Id)).Flag);
        Assert.Equal(3L, await ReactivationRecordAsync(w.Tenant));

        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.PendingDeletion);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active); // version 7
        await SettleAsync(Worker, w.Tenant);
        Assert.True((await HeaderAsync(w.Tenant, menu.Id)).Flag);
        Assert.Equal(7L, await ReactivationRecordAsync(w.Tenant));
    }

    /// <summary>
    /// A marking that stopped part-way (one menu marked, no record — the state a crash or an error leaves) is finished
    /// by the message's retry; if that message ended in the DLQ, by the reconciler. Nothing is missed silently.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reactivation_marking_that_stopped_part_way_is_finished(bool messageInTheDlq)
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menus = new[] { (await MenuAsync(w, w.Downtown)).Id, (await MenuAsync(w, w.Airport)).Id, (await MenuAsync(w)).Id };
        foreach (var menu in menus)
        {
            await RequestAsync(w, menu);
        }

        await SettleAsync(Worker, w.Tenant);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);
        await Sql.ExecuteAsync(db.AdminConnectionString,
            "DELETE FROM tenancy.outbox WHERE tenant_id = @t AND type = 'tenancy.tenant_status_changed' AND published_at IS NULL", ("t", w.Tenant));
        await SetFlagAsync(w.Tenant, menus[0], true); // the first menu was marked, then the handler failed
        Assert.Null(await ReactivationRecordAsync(w.Tenant));
        Assert.False((await HeaderAsync(w.Tenant, menus[1])).Flag);

        if (messageInTheDlq)
        {
            Assert.Equal(1, await Reactivations().RunOnceAsync(t => t == w.Tenant, Ct));
        }
        else
        {
            await DeliverToMenusAsync(w.Tenant, new TenantStatusChangedEvent(w.Tenant, TenantStatuses.Active, 3)); // the SQS retry
        }

        foreach (var menu in menus)
        {
            Assert.True((await HeaderAsync(w.Tenant, menu)).Flag);
        }

        Assert.Equal(3L, await ReactivationRecordAsync(w.Tenant));
        Assert.Equal(0, await Reactivations().RunOnceAsync(t => t == w.Tenant, Ct)); // done: nothing more
    }

    /// <summary>
    /// D6-13: a publish whose build read the catalog before a suspension must not commit (or report UNCHANGED) after
    /// the reactivation: it would clear the flag the reactivation set, although a catalog change made while the
    /// business was suspended never reached the menu. The commit sees the status version changed and builds again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_build_that_spans_a_suspension_and_reactivation_builds_again_instead_of_committing(bool unchanged)
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown);
        if (unchanged)
        {
            await RequestAsync(w, menu.Id);
            await SettleAsync(Worker, w.Tenant);
        }

        var job = await RequestAsync(w, menu.Id);
        var revision = await PointerRevisionAsync(w.Tenant, menu.Id);
        host.Observer.OnStep = async (step, _) =>
        {
            if (step == PublishJobStep.AfterSourceRead)
            {
                host.Observer.OnStep = null;
                await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
                await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);
            }
        };

        await Assert.ThrowsAsync<PublishRetryException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
        Assert.Equal(JobStatuses.Building, (await JobAsync(w, menu.Id, job.JobId)).Status); // nothing committed, lease given back
        Assert.Equal(revision, await PointerRevisionAsync(w.Tenant, menu.Id));
        Assert.Equal(0, await Sql.ScalarAsync<long>(db.AdminConnectionString,
            "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t AND payload->>'recheckReason' IS NOT NULL", ("t", w.Tenant)));

        // The retry builds from a fresh read, after the reactivation, and completes.
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal(unchanged ? JobStatuses.Unchanged : JobStatuses.Committed, (await JobAsync(w, menu.Id, job.JobId)).Status);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(3L, await ReactivationRecordAsync(w.Tenant));
    }

    // ---------------------------------------------------------------- location and profile changes (D6-14)

    [Fact]
    public async Task Deactivating_a_location_shows_unavailable_and_reactivating_it_brings_its_menus_back_without_a_republish()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown, w.Airport);
        await RequestAsync(w, menu.Id);
        await SettleAsync(Worker, w.Tenant);
        var airport = (await ManifestLab.FileAsync(w.Tenant, w.Airport))!;

        await UpdateLocationAsync(w, w.Downtown, new { status = "inactive" });
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal("unavailable", (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Status);
        Assert.Equal(airport.ETag, (await ManifestLab.FileAsync(w.Tenant, w.Airport))!.ETag); // only that location

        await UpdateLocationAsync(w, w.Downtown, new { status = "active" });
        await SettleAsync(Worker, w.Tenant);
        var downtown = (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!;
        Assert.Equal((menu.Id, 1L), downtown.Menus.Single()); // still on the menu (D6-14), no new publish

        await UpdateLocationAsync(w, w.Downtown, new { timezone = "America/Chicago" });
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal("America/Chicago", (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json["timeZone"]!.GetValue<string>());

        // The guest page shows the name (D7-14); the location type isn't public, so it writes no event.
        await UpdateLocationAsync(w, w.Downtown, new { name = "Downtown terrace" });
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal("Downtown terrace", (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json["locationName"]!.GetValue<string>());
        var events = await Sql.ScalarAsync<long>(db.AdminConnectionString,
            "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t AND type = 'tenancy.location_changed'", ("t", w.Tenant));
        await UpdateLocationAsync(w, w.Downtown, new { locationType = "terrace" });
        Assert.Equal(events, await Sql.ScalarAsync<long>(db.AdminConnectionString,
            "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t AND type = 'tenancy.location_changed'", ("t", w.Tenant)));
    }

    [Fact]
    public async Task Changing_the_business_languages_rebuilds_every_location()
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
        var otherFile = (await ManifestLab.FileAsync(other.Tenant, other.Downtown))!;

        AssertStatus(HttpStatusCode.OK, await w.Owner.SendAsync(HttpMethod.Put, "/api/tenant", w.Tenant, new { supportedLanguages = new[] { "en-US", "es-US" } }));
        await SettleAsync(Worker, w.Tenant);

        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            var languages = (await ManifestLab.FileAsync(w.Tenant, location))!.Json["languages"]!.AsArray().Select(l => l!.GetValue<string>());
            Assert.Equal(["en-US", "es-US"], languages);
        }

        Assert.Equal(otherFile.ETag, (await ManifestLab.FileAsync(other.Tenant, other.Downtown))!.ETag);
    }

    [Fact]
    public async Task The_reconciler_rebuilds_a_location_whose_change_event_was_lost()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown, w.Airport);
        await RequestAsync(w, menu.Id);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(0, (await Reconciler().RunOnceAsync(t => t == w.Tenant, Ct)).ChangedInputs); // built from the current inputs

        await UpdateLocationAsync(w, w.Downtown, new { timezone = "America/Denver" });
        await Sql.ExecuteAsync(db.AdminConnectionString,
            "DELETE FROM tenancy.outbox WHERE tenant_id = @t AND type = 'tenancy.location_changed'", ("t", w.Tenant)); // lost

        var repairs = await Reconciler().RunOnceAsync(t => t == w.Tenant, Ct);
        Assert.Equal(1, repairs.ChangedInputs);
        Assert.Equal(PublishingReconciler.InputsMarkReason, (await ItemAsync(LocationPk(w.Tenant, w.Downtown), "MANIFEST"))!["lastMarkReason"].S);
        Assert.Equal(0, (await Reconciler().RunOnceAsync(t => t == w.Tenant, Ct)).ChangedInputs); // dirty now: not marked twice

        await SettleAsync(Worker, w.Tenant);
        Assert.Equal("America/Denver", (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json["timeZone"]!.GetValue<string>());
        Assert.Equal(0, (await Reconciler().RunOnceAsync(t => t == w.Tenant, Ct)).ChangedInputs);
    }

    // ---------------------------------------------------------------- the scheduled reconciler (D6-15)

    [Fact]
    public async Task The_reconciler_requeues_a_stuck_job_and_skips_a_business_being_deleted()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown);
        var job = await RequestAsync(w, menu.Id);
        var mine = (Guid t) => t == w.Tenant;
        Assert.Equal(0, (await Reconciler().RunOnceAsync(mine, Ct)).StuckJobs); // not stuck yet

        host.Clock.Advance(TimeSpan.FromMinutes(16)); // its message ended in the DLQ
        Assert.Equal(1, (await Reconciler().RunOnceAsync(mine, Ct)).StuckJobs);
        Assert.Equal(0, (await Reconciler().RunOnceAsync(mine, Ct)).StuckJobs); // one message per period
        Assert.Contains((await ItemsAsync(w.Tenant)).Values,
            i => i.TryGetValue("type", out var t) && t.S == PublishingStore.MessagePublishJobRequested && i.ContainsKey("GSI2PK"));

        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu.Id, job.JobId)).Status);

        // A business being deleted: nothing is written for it, whatever is stuck.
        var second = await RequestAsync(w, (await MenuAsync(w, w.Airport)).Id);
        host.Clock.Advance(TimeSpan.FromMinutes(16));
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.PendingDeletion);
        await Sql.ExecuteAsync(db.PlatformConnectionString, "UPDATE tenancy.tenants SET status = 'deleting' WHERE id = @t", ("t", w.Tenant));
        Assert.Equal(0, (await Reconciler().RunOnceAsync(mine, Ct)).Total);
        Assert.Null((await ItemAsync(MenuPk(w.Tenant, second.MenuId), $"JOB#{second.JobId:D}"))!.GetValueOrDefault("requeuedAt"));
    }

    [Fact]
    public async Task The_reconciler_finishes_a_committed_job_whose_commit_event_was_lost()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown, w.Airport);
        var job = await RequestAsync(w, menu.Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await DeleteDynamoOutboxAsync(w.Tenant); // MenuPublicationCommitted is lost
        var mine = (Guid t) => t == w.Tenant;
        Assert.Equal(0, (await Reconciler().RunOnceAsync(mine, Ct)).WaitingJobs); // not overdue yet

        host.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(1, (await Reconciler().RunOnceAsync(mine, Ct)).WaitingJobs);
        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            Assert.Equal(PublishingReconciler.WaitingMarkReason, (await ItemAsync(LocationPk(w.Tenant, location), "MANIFEST"))!["lastMarkReason"].S);
        }

        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu.Id, job.JobId)).Status);
        Assert.Equal((menu.Id, 1L), (await ManifestLab.FileAsync(w.Tenant, w.Airport))!.Menus.Single());
    }

    /// <summary>The general reconciler retries a location left dirty after a DLQ for every business (the takedown only checks recent status changes).</summary>
    [Fact]
    public async Task The_reconciler_retries_a_stuck_manifest_of_an_active_business()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown);
        var job = await RequestAsync(w, menu.Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await RelayDynamoUntilSentAsync(Worker, w.Tenant);
        await Worker.DrainAsync(QueueNames.Events); // the location is marked dirty...
        await DeleteDynamoOutboxAsync(w.Tenant);     // ...and its build message ends in the DLQ
        await Sql.ExecuteAsync(db.AdminConnectionString,
            "ALTER TABLE tenancy.tenants DISABLE TRIGGER tenants_status_version; " +
            "UPDATE tenancy.tenants SET status_changed_at = now() - interval '30 days' WHERE id = @t; " +
            "ALTER TABLE tenancy.tenants ENABLE TRIGGER tenants_status_version;", ("t", w.Tenant));

        host.Clock.Advance(TimeSpan.FromMinutes(16));
        var repairs = await Reconciler().RunOnceAsync(t => t == w.Tenant, Ct);
        Assert.Equal((0, 1), (repairs.Takedown, repairs.StuckManifests));

        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu.Id, job.JobId)).Status);
    }

    [Fact]
    public async Task The_reconciler_releases_a_lock_left_by_a_finished_job_but_never_a_working_one()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown);
        var job = await RequestAsync(w, menu.Id);
        Assert.NotNull((await ItemAsync(MenuPk(w.Tenant, menu.Id), "ACTIVEJOB"))!.GetValueOrDefault("GSI2PK"));
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await SettleAsync(Worker, w.Tenant);

        // A lock that outlived its job (shouldn't happen: the job's own transaction deletes it).
        await PutLeftoverLockAsync(w.Tenant, menu.Id, job.JobId);
        var mine = (Guid t) => t == w.Tenant;
        Assert.Equal(0, (await Reconciler().RunOnceAsync(mine, Ct)).LeftoverLocks); // younger than 15 minutes
        host.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(1, (await Reconciler().RunOnceAsync(mine, Ct)).LeftoverLocks);
        Assert.Null(await ItemAsync(MenuPk(w.Tenant, menu.Id), "ACTIVEJOB"));

        // The menu can be published again; a lock held by a waiting job is left alone.
        AssertStatus(HttpStatusCode.OK, await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/sections/{menu.Section1}/items/{menu.Item1}/sold-out",
            w.Tenant, new { soldOut = true, draftVersion = await DraftVersionAsync(w, menu.Id) }));
        var next = await RequestAsync(w, menu.Id);
        host.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(0, (await Reconciler().RunOnceAsync(mine, Ct)).LeftoverLocks);
        Assert.Equal(next.JobId.ToString("D"), (await ItemAsync(MenuPk(w.Tenant, menu.Id), "ACTIVEJOB"))!["jobId"].S);
        await SettleAsync(Worker, w.Tenant);
    }

    [Fact]
    public async Task Only_one_worker_sweeps_at_a_time_and_a_failing_sweep_does_not_stop_the_others()
    {
        Assert.Equal(["ratelimit_cleanup", "tenant_exports", "menus.reactivation", "publishing", "version_cleanup"], Worker.Services.GetServices<IReconcilerSweep>().Select(s => s.Name));

        var counting = new CountingSweep();
        var reconciler = new ScheduledReconciler(
            [new FailingSweep(), counting], Worker.Services.GetRequiredService<PlatformDataSource>(), NullLogger<ScheduledReconciler>.Instance);
        await using (var other = new NpgsqlConnection(db.PlatformConnectionString))
        {
            await other.OpenAsync(Ct);
            await using var take = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", other);
            take.Parameters.AddWithValue("k", ScheduledReconciler.AdvisoryLockKey);
            await take.ExecuteNonQueryAsync(Ct);

            var skipped = await reconciler.RunOnceAsync(Ct); // another worker is sweeping
            Assert.False(skipped.Ran);
            Assert.Equal(0, counting.Runs);

            // Released explicitly: a closed pooled connection keeps its session lock.
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", other);
            release.Parameters.AddWithValue("k", ScheduledReconciler.AdvisoryLockKey);
            Assert.Equal(true, await release.ExecuteScalarAsync(Ct));
        }

        var pass = await reconciler.RunOnceAsync(Ct);
        Assert.True(pass.Ran);
        Assert.Equal(["failing"], pass.Failed);
        Assert.Equal(1, counting.Runs);
        Assert.Equal(2, pass.Repairs["counting"]);
        Assert.True((await reconciler.RunOnceAsync(Ct)).Ran); // the lock was released
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Header(bool Flag, long DraftVersion, long ChangeSeq, long PublicationRevision);

    private sealed class FailingSweep : IReconcilerSweep
    {
        public string Name => "failing";

        public Task<int> RunOnceAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("sweep failed");
    }

    private sealed class CountingSweep : IReconcilerSweep
    {
        public int Runs { get; private set; }

        public string Name => "counting";

        public Task<int> RunOnceAsync(CancellationToken cancellationToken)
        {
            Runs++;
            return Task.FromResult(2);
        }
    }

    private PublishingReconciler Reconciler() => Worker.Services.GetRequiredService<PublishingReconciler>();

    private ReactivationReconciler Reactivations() => Worker.Services.GetRequiredService<ReactivationReconciler>();

    private ITenancyApi Tenancy() => Worker.Services.CreateScope().ServiceProvider.GetRequiredService<ITenancyApi>();

    private static async Task UpdateLocationAsync(PublishWorld w, Guid location, object body) =>
        AssertStatus(HttpStatusCode.OK, await w.Owner.SendAsync(HttpMethod.Put, $"/api/locations/{location}", w.Tenant, body));

    private async Task<long> StatusEventsAsync(Guid tenant) =>
        await Sql.ScalarAsync<long>(db.AdminConnectionString,
            "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t AND type = 'tenancy.tenant_status_changed'", ("t", tenant))
        + 1000 * await Sql.ScalarAsync<long>(db.AdminConnectionString, "SELECT status_version FROM tenancy.tenants WHERE id = @t", ("t", tenant));

    private static async Task<Header> HeaderAsync(Guid tenant, Guid menuId)
    {
        var item = (await DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = DynamoDbFixture.Table("menus"),
            Key = new Dictionary<string, AttributeValue> { ["PK"] = new($"T#{tenant:D}"), ["SK"] = new($"MENU#{menuId:D}") },
            ConsistentRead = true,
        }, Ct)).Item;
        static long Read(Dictionary<string, AttributeValue> i, string name) =>
            i.TryGetValue(name, out var v) ? long.Parse(v.N, CultureInfo.InvariantCulture) : 0;
        return new Header(item["hasUnpublishedChanges"].BOOL == true, Read(item, "draftVersion"), Read(item, "changeSeq"), Read(item, "publicationRevision"));
    }

    private static async Task SetFlagAsync(Guid tenant, Guid menuId, bool value) =>
        await DynamoDbFixture.Current.Client.UpdateItemAsync(new UpdateItemRequest
        {
            TableName = DynamoDbFixture.Table("menus"),
            Key = new Dictionary<string, AttributeValue> { ["PK"] = new($"T#{tenant:D}"), ["SK"] = new($"MENU#{menuId:D}") },
            UpdateExpression = "SET hasUnpublishedChanges = :v",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":v"] = new() { BOOL = value } },
        }, Ct);

    private static async Task<long?> ReactivationRecordAsync(Guid tenant)
    {
        var item = (await DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = DynamoDbFixture.Table("menus"),
            Key = new Dictionary<string, AttributeValue> { ["PK"] = new($"T#{tenant:D}"), ["SK"] = new("REACTIVATION") },
            ConsistentRead = true,
        }, Ct)).Item;
        return item is { Count: > 0 } ? long.Parse(item["handledStatusVersion"].N, CultureInfo.InvariantCulture) : null;
    }

    private static async Task<long> PointerRevisionAsync(Guid tenant, Guid menuId) =>
        await ItemAsync(MenuPk(tenant, menuId), "CURRENT") is { } current ? long.Parse(current["pointerRevision"].N, CultureInfo.InvariantCulture) : 0;

    /// <summary>Delivers a status event to the Menus reactivation handler, as the consumer would (a redelivery or a duplicate).</summary>
    private async Task DeliverToMenusAsync(Guid tenant, TenantStatusChangedEvent payload)
    {
        var registration = Worker.Services.GetRequiredService<MessageHandlerRegistry>()
            .For(QueueNames.Events, TenancyEvents.TenantStatusChanged).Single(r => r.HandlerType == typeof(TenantReactivationHandler));
        var scope = Worker.Services.CreateAsyncScope();
        await using (scope)
        {
            scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
            var handler = (IMessageHandler)scope.ServiceProvider.GetRequiredService(registration.HandlerType);
            await handler.HandleAsync(new InboundMessage(
                Guid.NewGuid(), QueueNames.Events, TenancyEvents.TenantStatusChanged, tenant, JsonSerializer.Serialize(payload, Json), 1), Ct);
        }
    }

    /// <summary>Removes the tenant's unsent Publishing outbox items: their messages never reach SQS (lost, or ended in the DLQ).</summary>
    private static async Task DeleteDynamoOutboxAsync(Guid tenant)
    {
        var client = DynamoDbFixture.Current.Client;
        var items = await client.QueryAsync(new QueryRequest
        {
            TableName = DynamoDbFixture.Table(PublishingTable.Name),
            KeyConditionExpression = "PK = :pk",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":pk"] = new($"T#{tenant:D}#OUTBOX") },
            ConsistentRead = true,
        }, Ct);
        foreach (var item in items.Items)
        {
            await client.DeleteItemAsync(DynamoDbFixture.Table(PublishingTable.Name),
                new Dictionary<string, AttributeValue> { ["PK"] = item["PK"], ["SK"] = item["SK"] }, Ct);
        }
    }

    /// <summary>A raw <c>ACTIVEJOB</c> as <see cref="PublishingStore.RequestJobAsync"/> writes it (with its tenant tags), for a finished job.</summary>
    private static async Task PutLeftoverLockAsync(Guid tenant, Guid menuId, Guid jobId)
    {
        var at = DateTimeOffset.UtcNow.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        await DynamoDbFixture.Current.Client.PutItemAsync(DynamoDbFixture.Table(PublishingTable.Name), new Dictionary<string, AttributeValue>
        {
            ["PK"] = new(MenuPk(tenant, menuId)),
            ["SK"] = new("ACTIVEJOB"),
            ["TENANT_PK"] = new($"T#{tenant:D}"),
            ["TENANT_SK"] = new($"{MenuPk(tenant, menuId)}|ACTIVEJOB"),
            ["entity"] = new("ACTIVEJOB"),
            ["jobId"] = new(jobId.ToString("D")),
            ["type"] = new(JobTypes.Publish),
            ["createdAt"] = new(at),
            ["GSI2PK"] = new(PublishingStore.ActiveJobWorkPartition),
            ["GSI2SK"] = new($"{at}#{menuId:D}"),
        }, Ct);
    }
}
