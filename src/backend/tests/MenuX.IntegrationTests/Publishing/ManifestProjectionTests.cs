using System.Net;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing.Application;
using MenuX.Publishing.Contracts;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// From a commit to a public manifest to LIVE (slice 5d; doc 04 §4.1 step 7, D5-9, D5-19): the marking of every
/// affected location, jobs waiting together, the LIVE check, and tenants deleted in between (doc 07 §7.3).
/// Most tests deliver messages by hand, so each one fixes its ordering.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class ManifestProjectionTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WorkerHarness Worker => host.Worker;

    private ManifestLab Lab => new(host.Worker, db);

    // ---- the whole path ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_publish_reaches_the_public_manifest_of_every_location_and_the_job_becomes_LIVE()
    {
        var (w, menu) = await SetUpAsync(both: true);
        var job = await RequestAsync(w, menu.Id);

        await SettleAsync(w); // outbox, SQS and every handler, as in production

        Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu.Id, job.JobId)).Status);
        var current = (await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT"))!;
        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            var file = (await ManifestLab.FileAsync(w.Tenant, location))!;
            var expected = JsonSerializer.SerializeToNode(new
            {
                schemaVersion = 1,
                generation = file.Json["generation"]!.GetValue<long>(),
                status = "available",
                businessName = "Test Bistro",
                locationName = "Downtown", // the helper names every location so
                timeZone = "America/New_York",
                defaultLanguage = "en-US",
                languages = new[] { "en-US" },
                marketPack = file.Json["marketPack"]!.GetValue<string>(),
                menus = new[] { new { menuId = menu.Id, name = MenuChangeRoutes.Text("Lunch"), publishNumber = 1, snapshotKey = current["snapshotKey"].S, schedule = (object?)null } },
            });
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(expected, file.Json), file.Json.ToJsonString());
            Assert.Equal(("public, max-age=30", "application/json"), (file.CacheControl, file.ContentType));
            Assert.Equal(file.Generation, file.Json["generation"]!.ToJsonString());

            var manifest = (await ItemAsync(LocationPk(w.Tenant, location), "MANIFEST"))!;
            Assert.False(manifest["dirty"].BOOL);
            Assert.Equal((manifest["dirtyVersion"].N, file.ETag), (manifest["builtVersion"].N, manifest["builtETag"].S));
            Assert.Empty(manifest.Keys.Intersect(["GSI2PK", "GSI2SK", "buildLeaseOwner", "buildLeaseUntil", "waitingJobs"]));
        }

        var item = await JobItemAsync(w, menu.Id, job.JobId);
        Assert.Equal(2, item["awaitVersions"].M.Count);
        Assert.False(item.ContainsKey("GSI2PK")); // no open work left
        Assert.True(item.ContainsKey("ttl"));
        var live = Assert.Single(await MessagesAsync(w.Tenant, PublishingEvents.MenuLive));
        Assert.Contains(job.JobId.ToString("D"), live, StringComparison.Ordinal);
    }

    // ---- LIVE -------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_job_is_LIVE_only_after_the_last_location_was_rebuilt()
    {
        var (w, menu) = await SetUpAsync(both: true);
        var job = await CommitAsync(w, menu.Id);
        await DeliverCommitsAsync(w);

        await BuildAsync(w, w.Downtown);
        await DeliverLiveChecksAsync(w);
        Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, job)).Status);

        await BuildAsync(w, w.Airport);
        await DeliverLiveChecksAsync(w);
        Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu.Id, job)).Status);

        // Duplicates of everything change nothing.
        var before = await ItemsAsync(w.Tenant);
        await DeliverLiveChecksAsync(w);
        await DeliverCommitsAsync(w);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), (await ItemsAsync(w.Tenant)).Keys.Order(StringComparer.Ordinal));
        Assert.Single(await MessagesAsync(w.Tenant, PublishingEvents.MenuLive));
    }

    [Fact]
    public async Task A_location_the_menu_left_is_rebuilt_without_it_before_the_job_is_LIVE()
    {
        var (w, menu) = await SetUpAsync(both: true);
        await CommitAsync(w, menu.Id);
        await DeliverCommitsAsync(w);
        await BuildAsync(w, w.Downtown, w.Airport);
        Assert.Single((await ManifestLab.FileAsync(w.Tenant, w.Airport))!.Menus);

        AssertStatus(HttpStatusCode.OK, await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", w.Tenant,
            new { locationIds = new[] { w.Downtown }, draftVersion = await DraftVersionAsync(w, menu.Id) }));
        var second = await CommitAsync(w, menu.Id);
        await DeliverCommitsAsync(w);
        await BuildAsync(w, w.Downtown);
        await DeliverLiveChecksAsync(w);
        Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, second)).Status); // still shown at the airport

        await BuildAsync(w, w.Airport);
        await DeliverLiveChecksAsync(w);
        Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu.Id, second)).Status);
        var airport = (await ManifestLab.FileAsync(w.Tenant, w.Airport))!;
        Assert.Equal("available", airport.Status);
        Assert.Empty(airport.Menus);
        Assert.Equal((menu.Id, 2L), (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Menus.Single());
    }

    [Fact]
    public async Task Several_jobs_wait_for_one_location_and_one_build_makes_all_of_them_LIVE()
    {
        var (w, lunch) = await SetUpAsync();
        var dinner = await MenuAsync(w, w.Downtown);
        var jobs = new List<(Guid Menu, Guid Job)>
        {
            (lunch.Id, await CommitAsync(w, lunch.Id)),
            (dinner.Id, await CommitAsync(w, dinner.Id)),
        };
        await ChangeAsync(w, lunch);
        jobs.Add((lunch.Id, await CommitAsync(w, lunch.Id))); // two publishes of one menu in a row
        await DeliverCommitsAsync(w);

        // No job has overwritten another.
        var state = (await Lab.StateAsync(w.Tenant, w.Downtown))!;
        Assert.Equal(jobs.Select(j => j.Job).Order(), state.WaitingJobs.Select(j => j.JobId).Order());

        await BuildAsync(w, w.Downtown);
        Assert.Single(await MessagesAsync(w.Tenant, PublishingStore.MessageLiveCheck)); // one build, one check for all
        await DeliverLiveChecksAsync(w);

        foreach (var (menu, job) in jobs)
        {
            Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu, job)).Status);
        }

        Assert.Equal(new[] { (lunch.Id, 2L), (dinner.Id, 1L) }.Order(), (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Menus.Order());
    }

    [Fact]
    public async Task A_job_that_starts_waiting_during_a_build_is_kept_for_the_next_generation()
    {
        var (w, lunch) = await SetUpAsync();
        var dinner = await MenuAsync(w, w.Downtown);
        var first = await CommitAsync(w, lunch.Id);
        await DeliverCommitsAsync(w);
        var builder = Lab.Builder(w.Tenant, w.Downtown, new ManualClock());
        await builder.ToAsync(ManifestBuildStep.AfterPut);

        var second = await CommitAsync(w, dinner.Id);
        await DeliverCommitsAsync(w); // the clear that follows was read before this marking
        Assert.Null(await builder.FinishAsync());

        Assert.Empty((await Lab.StateAsync(w.Tenant, w.Downtown))!.WaitingJobs);
        await DeliverLiveChecksAsync(w);
        Assert.Equal(JobStatuses.Live, (await JobAsync(w, lunch.Id, first)).Status);
        Assert.Equal(JobStatuses.Live, (await JobAsync(w, dinner.Id, second)).Status);
    }

    [Fact]
    public async Task A_crash_between_the_clear_and_LIVE_loses_nothing()
    {
        var (w, menu) = await SetUpAsync();
        var job = await CommitAsync(w, menu.Id);
        await DeliverCommitsAsync(w);
        await BuildAsync(w, w.Downtown);

        // The worker died right after the clear: the check is already in the outbox, written by the same transaction.
        Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, job)).Status);
        Assert.Empty((await Lab.StateAsync(w.Tenant, w.Downtown))!.WaitingJobs);
        Assert.Contains(job.ToString("D"), Assert.Single(await MessagesAsync(w.Tenant, PublishingStore.MessageLiveCheck)), StringComparison.Ordinal);

        await SettleAsync(w);
        Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu.Id, job)).Status);
    }

    [Theory]
    [InlineData(false)] // the handler crashed after marking, before it stored the awaited versions
    [InlineData(true)] // the build and its check were faster than storing them
    public async Task A_build_that_finishes_before_the_awaited_versions_are_stored_still_leads_to_LIVE(bool stored)
    {
        var (w, menu) = await SetUpAsync();
        var job = await CommitAsync(w, menu.Id);
        var waiting = new WaitingJob(menu.Id, job);
        await Lab.InTenantAsync(w.Tenant, async sp =>
        {
            var store = sp.GetRequiredService<PublishingStore>();
            var version = await store.MarkManifestDirtyForJobAsync(w.Downtown, waiting, "test", DateTimeOffset.UtcNow, Ct);
            await BuildAsync(w, w.Downtown);
            await DeliverLiveChecksAsync(w); // too early: nothing to compare with
            Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, job)).Status);
            if (stored)
            {
                var committed = (await store.GetJobAsync(menu.Id, job, Ct))!;
                Assert.True(await store.TrySetAwaitVersionsAsync(committed, new Dictionary<Guid, long> { [w.Downtown] = version!.Value }, DateTimeOffset.UtcNow, Ct));
            }

            return true;
        });

        await DeliverCommitsAsync(w); // redelivery
        if (!stored)
        {
            await BuildAsync(w, w.Downtown);
            await DeliverLiveChecksAsync(w);
        }

        Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu.Id, job)).Status);
    }

    [Fact]
    public async Task A_pending_status_recheck_survives_LIVE()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        host.Tenancy.FenceLosesLock = true;
        host.Tenancy.RecheckFailures = 1;
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await DeliverCommitsAsync(w);
        await BuildAsync(w, w.Downtown);
        await DeliverLiveChecksAsync(w);
        var item = await JobItemAsync(w, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Live, true), (item["status"].S, item["recheckPending"].BOOL == true));

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId); // the re-check's own message
        item = await JobItemAsync(w, menu.Id, job.JobId);
        Assert.Equal(JobStatuses.Live, item["status"].S);
        Assert.False(item.ContainsKey("recheckPending"));
        Assert.Equal(2, host.Tenancy.RecheckRequests);
    }

    // ---- the deferred message ---------------------------------------------------------------------------

    [Fact]
    public async Task A_message_that_meets_a_valid_lease_returns_from_SQS_when_the_lease_ends()
    {
        var (w, menu) = await SetUpAsync();
        await CommitAsync(w, menu.Id);
        await RelayDynamoUntilSentAsync(Worker, w.Tenant);
        await Worker.DrainAsync(QueueNames.Publishing);
        await Worker.DrainAsync(QueueNames.Events); // marks the location

        // A builder of another worker claims and dies; about three seconds of its lease are left.
        var claimed = new ManualClock();
        claimed.Advance(host.Clock.GetUtcNow() - claimed.GetUtcNow() + TimeSpan.FromSeconds(3) - TimeSpan.FromSeconds(60));
        var dead = Lab.Builder(w.Tenant, w.Downtown, claimed);
        await dead.ToAsync(ManifestBuildStep.AfterClaim);
        await dead.CrashAsync();

        await RelayDynamoUntilSentAsync(Worker, w.Tenant);
        Assert.Equal(1, await Worker.PollAsync(QueueNames.Publishing));
        Assert.Null(await ManifestLab.FileAsync(w.Tenant, w.Downtown)); // no takeover
        var queue = await Worker.QueueUrlAsync(QueueNames.Publishing);
        Assert.Equal((0, 1), await Worker.CountAsync(queue)); // hidden, not deleted (ordinary retries return at once here)

        for (var i = 0; i < 15 && await ManifestLab.FileAsync(w.Tenant, w.Downtown) is null; i++)
        {
            await Worker.PollAsync(QueueNames.Publishing); // long poll
        }

        Assert.Single((await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Menus);
        Assert.Equal((0, 0), await Worker.CountAsync(queue));
    }

    // ---- unavailable locations --------------------------------------------------------------------------

    [Fact]
    public async Task An_inactive_location_gets_an_unavailable_manifest_and_the_others_stay()
    {
        var (w, menu) = await SetUpAsync(both: true);
        await CommitAsync(w, menu.Id);
        await Sql.ExecuteAsync(db.AdminConnectionString, "UPDATE tenancy.locations SET status = 'inactive' WHERE id = @l", ("l", w.Airport));
        await DeliverCommitsAsync(w);
        await BuildAsync(w, w.Downtown, w.Airport);

        var closed = (await ManifestLab.FileAsync(w.Tenant, w.Airport))!;
        Assert.Equal(["generation", "schemaVersion", "status"], closed.Json.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal("unavailable", closed.Status);
        Assert.Equal("available", (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Status);
    }

    // ---- deletion ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("commit-event")]
    [InlineData("builder")]
    [InlineData("live-check")]
    public async Task Jobs_of_a_tenant_being_deleted_end_instead_of_staying_COMMITTED(string reachedBy)
    {
        var (w, menu) = await SetUpAsync();
        var jobs = new List<Guid> { await CommitAsync(w, menu.Id) };
        if (reachedBy != "commit-event")
        {
            await ChangeAsync(w, menu);
            jobs.Add(await CommitAsync(w, menu.Id));
            await DeliverCommitsAsync(w);
        }

        if (reachedBy == "live-check")
        {
            await BuildAsync(w, w.Downtown);
        }

        await SetDeletingAsync(w.Tenant);
        var before = (await ItemsAsync(w.Tenant)).Keys.Order(StringComparer.Ordinal).ToList();
        await (reachedBy switch
        {
            "commit-event" => DeliverCommitsAsync(w),
            "builder" => BuildAsync(w, w.Downtown),
            _ => DeliverLiveChecksAsync(w),
        });

        foreach (var job in jobs)
        {
            var item = await JobItemAsync(w, menu.Id, job);
            Assert.Equal(JobStatuses.Failed, item["status"].S);
            Assert.Contains(PublishErrorCodes.TenantDeleted, (await Lab.InTenantAsync(w.Tenant, sp =>
                sp.GetRequiredService<PublishingStore>().GetJobAsync(menu.Id, job, Ct)))!.Errors.Select(e => e.Code));
            Assert.False(item.ContainsKey("GSI2PK")); // nothing looks like open work
        }

        Assert.Equal(before, (await ItemsAsync(w.Tenant)).Keys.Order(StringComparer.Ordinal)); // no item created: no outbox, no MANIFEST
        if (reachedBy == "builder")
        {
            Assert.Null(await ManifestLab.FileAsync(w.Tenant, w.Downtown));
        }
    }

    public static MatrixTheoryData<ManifestBuildStep, bool, bool> LateBuilders { get; } =
        new([ManifestBuildStep.AfterClaim, ManifestBuildStep.BeforePut, ManifestBuildStep.AfterPut], [true, false], [true, false]);

    /// <summary>
    /// A builder stopped at any point while the whole purge runs, with its lease still valid or over, with or without
    /// an earlier manifest: nothing of the tenant may exist afterwards, and the other tenant keeps everything.
    /// </summary>
    [Theory]
    [MemberData(nameof(LateBuilders))]
    public async Task A_late_builder_never_recreates_what_the_purge_removed(ManifestBuildStep pausedAt, bool leaseOver, bool hadManifest)
    {
        host.Reset();
        var clock = new ManualClock();
        var (tenant, location, menu) = await SeedAsync(clock);
        var (other, otherLocation, _) = await SeedAsync(clock);
        Assert.Null(await Lab.Builder(other, otherLocation, clock).FinishAsync());
        var otherItems = (await ItemsAsync(other)).Keys.Order(StringComparer.Ordinal).ToList();
        if (hadManifest)
        {
            Assert.Null(await Lab.Builder(tenant, location, clock).FinishAsync());
            await Lab.SetLiveAsync(tenant, location, menu, 2);
            await Lab.MarkAsync(tenant, location, clock);
        }

        var late = Lab.Builder(tenant, location, clock);
        await late.ToAsync(pausedAt);
        await SetDeletingAsync(tenant);
        if (leaseOver)
        {
            clock.Advance(TimeSpan.FromMinutes(31)); // the quiet period before the purge (doc 07 §7.3)
        }

        await Lab.PurgeAsync(tenant);
        Assert.Empty(await ItemsAsync(tenant));
        Assert.Null(await late.FinishAsync()); // acknowledged: no retries for a deleted tenant
        if (leaseOver && !hadManifest && pausedAt != ManifestBuildStep.AfterPut)
        {
            // "Create if absent" would succeed after a purge, so it must never be sent: a crash right after it would
            // leave the file behind. (With an earlier manifest, If-Match is refused by S3 itself.)
            Assert.Equal(0, late.Puts.Calls);
        }

        Assert.Empty(await ItemsAsync(tenant));
        Assert.Empty(await ManifestLab.ObjectVersionsAsync(tenant));
        Assert.Equal(otherItems, (await ItemsAsync(other)).Keys.Order(StringComparer.Ordinal));
        Assert.Single((await ManifestLab.FileAsync(other, otherLocation))!.Menus);
        await Lab.PurgeAsync(other);
    }

    [Fact]
    public async Task Messages_delivered_after_the_purge_create_nothing()
    {
        var (w, menu) = await SetUpAsync();
        await CommitAsync(w, menu.Id);
        await DeliverCommitsAsync(w);
        await BuildAsync(w, w.Downtown);
        var messages = (await ItemsAsync(w.Tenant)).Values.Where(i => i.ContainsKey("payload")).ToList();
        await SetDeletingAsync(w.Tenant);
        await Lab.PurgeAsync(w.Tenant);

        foreach (var message in messages.Where(m => Handles(m["queue"].S, m["type"].S)))
        {
            await DeliverAsync(w.Tenant, message["queue"].S, message["type"].S, message["payload"].S);
        }

        Assert.Empty(await ItemsAsync(w.Tenant));
        Assert.Empty(await ManifestLab.ObjectVersionsAsync(w.Tenant));
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    private async Task<(PublishWorld W, RouteMenu Menu)> SetUpAsync(bool both = false)
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        return (w, await MenuAsync(w, both ? [w.Downtown, w.Airport] : [w.Downtown]));
    }

    private async Task<(Guid Tenant, Guid Location, Guid Menu)> SeedAsync(ManualClock clock)
    {
        var tenant = await Lab.TenantAsync();
        var location = await Lab.LocationAsync(tenant);
        var menu = Guid.CreateVersion7();
        await Lab.SetLiveAsync(tenant, location, menu, 1);
        await Lab.MarkAsync(tenant, location, clock);
        return (tenant, location, menu);
    }

    private async Task<Guid> CommitAsync(PublishWorld w, Guid menuId)
    {
        var job = await RequestAsync(w, menuId);
        await RunJobAsync(Worker, w.Tenant, menuId, job.JobId);
        Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menuId, job.JobId)).Status);
        return job.JobId;
    }

    /// <summary>A draft edit, so the next publish isn't UNCHANGED.</summary>
    private static async Task ChangeAsync(PublishWorld w, RouteMenu menu) =>
        AssertStatus(HttpStatusCode.OK, await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/sections/{menu.Section1}/items/{menu.Item1}/sold-out", w.Tenant,
            new { soldOut = true, draftVersion = await DraftVersionAsync(w, menu.Id) }));

    private async Task BuildAsync(PublishWorld w, params Guid[] locations)
    {
        foreach (var location in locations)
        {
            Assert.Null(await Lab.Builder(w.Tenant, location, new ManualClock()).FinishAsync());
        }
    }

    private Task DeliverCommitsAsync(PublishWorld w) => DeliverAllAsync(w, QueueNames.Events, PublishingEvents.MenuPublicationCommitted);

    private Task DeliverLiveChecksAsync(PublishWorld w) => DeliverAllAsync(w, QueueNames.Publishing, PublishingStore.MessageLiveCheck);

    /// <summary>Delivers every message of the type the tenant ever wrote: earlier ones are the duplicates.</summary>
    private async Task DeliverAllAsync(PublishWorld w, string queue, string type)
    {
        var messages = await MessagesAsync(w.Tenant, type);
        Assert.NotEmpty(messages);
        foreach (var payload in messages)
        {
            await DeliverAsync(w.Tenant, queue, type, payload);
        }
    }

    private static async Task<List<string>> MessagesAsync(Guid tenant, string type) =>
        [.. (await ItemsAsync(tenant)).Values.Where(i => i.TryGetValue("type", out var t) && t.S == type && i.ContainsKey("payload")).Select(i => i["payload"].S)];

    private bool Handles(string queue, string type) => PublishingHandlers(queue, type).Any();

    private IEnumerable<MessageHandlerRegistration> PublishingHandlers(string queue, string type) =>
        Worker.Services.GetRequiredService<MessageHandlerRegistry>().For(queue, type).Where(r => r.HandlerType.Namespace == typeof(PublicationLiveness).Namespace);

    private async Task DeliverAsync(Guid tenant, string queue, string type, string payload)
    {
        var registration = PublishingHandlers(queue, type).Single();
        Assert.Equal(TenantRequirement.AnyStatus, registration.TenantRequirement);
        await Lab.InTenantAsync(tenant, async sp =>
        {
            await ((IMessageHandler)sp.GetRequiredService(registration.HandlerType))
                .HandleAsync(new InboundMessage(Guid.NewGuid(), queue, type, tenant, payload, 1), Ct);
            return true;
        });
    }

    private static async Task<Dictionary<string, AttributeValue>> JobItemAsync(PublishWorld w, Guid menuId, Guid jobId) =>
        (await ItemAsync(MenuPk(w.Tenant, menuId), $"JOB#{jobId:D}"))!;

    private async Task SetDeletingAsync(Guid tenant)
    {
        await TestDb.SetTenantStatusAsync(db, tenant, TenantStatuses.PendingDeletion);
        await Sql.ExecuteAsync(db.PlatformConnectionString, "UPDATE tenancy.tenants SET status = 'deleting' WHERE id = @t", ("t", tenant));
    }

    /// <summary>Relays and consumes until the tenant's work is done.</summary>
    private Task SettleAsync(PublishWorld w) => Publish.SettleAsync(Worker, w.Tenant);
}
