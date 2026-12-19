using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using MenuX.Catalog.Contracts;
using MenuX.Infrastructure.Messaging;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing.Application;
using MenuX.Publishing.Contracts;
using MenuX.Publishing.Domain;
using MenuX.Tenancy.Contracts;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Publish races (doc 10 §12.2 item 4; D5-2, D5-15, D5-20; slice 5e), protected: "unpublished changes" is never
/// cleared while the live menu is out of date, in every ordering of the capture, the catalog read, the commit, catalog
/// changes, draft edits and their events, with duplicates, late and reversed events and a lagging index; a crash at
/// each job step and of the outbox relay. <b>ROLLBACK and UNPUBLISH are simulated</b> (pointer update + real event):
/// that requirement stays open until week 6 runs these orderings with the real commits.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class PublishRaceTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>
{
    private const int Lanes = 6;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ConcurrentDictionary<Guid, JobRun> _runs = new();

    // ---- the orderings ---------------------------------------------------------------------------------

    private static IReadOnlyList<string> Base => Orderings.Merge("SRPL", "CE");

    private static IReadOnlyList<string> TwoChanges => // the events in order, late, and reversed
        [.. new[] { "CEce", "CcEe", "CceE" }.SelectMany(changes => Orderings.Merge("SRPL", changes))];

    private static IReadOnlyList<string> Duplicates => Orderings.Merge("SRPLM", "CEF");

    private static IReadOnlyList<string> DraftEdits => Orderings.Merge("QSRPL", "CE", "D");

    private static IReadOnlyList<string> Unchanged => Orderings.Merge("SPL", "CE");

    private static IReadOnlyList<string> Lagging => Orderings.Merge("SRPL", "CEK");

    /// <summary>A rollback or unpublish needs the menu's lock: it commits before the job is requested or after its commit.</summary>
    private static IReadOnlyList<string> Publications =>
        [.. Orderings.Merge("SRPL", "XY", "CE").Where(s => s.IndexOf('X') < s.IndexOf('S') || s.IndexOf('X') > s.IndexOf('P'))];

    /// <summary>The expected counts are worked out by hand, so a generator that loses cases (or all of them) fails.</summary>
    [Fact]
    public void The_generator_yields_every_ordering_once()
    {
        foreach (var (orderings, expected) in new[]
        {
            (Base, 15), (TwoChanges, 210), (Duplicates, 56), (DraftEdits, 168), (Unchanged, 10), (Lagging, 35), (Publications, 224),
        })
        {
            Assert.Equal(expected, orderings.Count);
            Assert.Equal(expected, orderings.Distinct(StringComparer.Ordinal).Count());
        }

        // D5-2's five steps {capture, catalog commit, catalog event, publish commit, clear}: all 10 orderings are there.
        Assert.Equal(10, Base.Select(s => s.Replace("R", "", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task Every_ordering_of_a_catalog_change_and_a_publish()
    {
        var results = await RunAllAsync(Base, RaceSetup.FirstPublish);
        Assert.Contains(results, r => r is { Stale: true, Flag: true });
        Assert.Contains(results, r => r is { Stale: false, Flag: false });
        Assert.All(results, r => Assert.Equal(JobStatuses.Committed, r.JobStatus));

        // The only false alarms are the ones D5-2 accepts: the change is in the snapshot, its event came after the capture.
        Assert.All(results.Where(r => !r.Stale && r.Flag), r =>
            Assert.True(r.Schedule.IndexOf('C') < r.Schedule.IndexOf('R') && r.Schedule.IndexOf('E') > r.Schedule.IndexOf('S'), r.Schedule));
    }

    [Fact]
    public Task Every_ordering_with_a_modifier_group_change() => RunAllAsync(Base, RaceSetup.ModifierGroup);

    [Fact]
    public Task Every_ordering_of_two_catalog_changes_with_late_and_reversed_events() => RunAllAsync(TwoChanges, RaceSetup.FirstPublish);

    [Fact]
    public Task Every_ordering_with_each_event_delivered_twice() => RunAllAsync(Duplicates, RaceSetup.FirstPublish);

    [Fact]
    public async Task Every_ordering_with_a_draft_edit_at_every_position()
    {
        var results = await RunAllAsync(DraftEdits, RaceSetup.FirstPublish);

        // Between the request and the capture the job is SUPERSEDED and publishes nothing; anywhere else it commits one draft.
        Assert.All(results, r => Assert.Equal(
            r.Schedule.IndexOf('D') > r.Schedule.IndexOf('Q') && r.Schedule.IndexOf('D') < r.Schedule.IndexOf('S') ? JobStatuses.Superseded : JobStatuses.Committed,
            r.JobStatus));
        Assert.Contains(results, r => r.JobStatus == JobStatuses.Superseded);
    }

    [Fact]
    public async Task Every_ordering_when_the_publish_ends_UNCHANGED()
    {
        var results = await RunAllAsync(Unchanged, RaceSetup.Unchanged);
        Assert.All(results, r => Assert.Equal(JobStatuses.Unchanged, r.JobStatus));
        Assert.Contains(results, r => r.Flag);
        Assert.Contains(results, r => !r.Flag);
    }

    [Theory]
    [InlineData(RaceSetup.Rollback)]
    [InlineData(RaceSetup.Unpublish)]
    public async Task Every_ordering_with_a_simulated_rollback_or_unpublish(RaceSetup setup)
    {
        var results = await RunAllAsync(Publications, setup);
        Assert.All(results.Where(r => r.Schedule.IndexOf('X') > r.Schedule.IndexOf('P')), r => Assert.True(r.Stale && r.Flag, r.Schedule));
        Assert.Contains(results, r => !r.Flag); // an earlier rollback doesn't keep a newer publish from clearing
    }

    [Fact]
    public async Task Every_ordering_when_the_index_lags_ends_flagged_after_the_coverage_check()
    {
        var results = await RunAllAsync(Lagging, RaceSetup.IndexLag);
        Assert.Contains(results, r => r is { Stale: true, Flag: true });
        Assert.Contains(results, r => r is { Stale: false, Flag: false });
    }

    // ---- the coverage check (D5-20) ---------------------------------------------------------------------

    [Fact]
    public async Task A_menu_missed_by_the_index_is_flagged_by_the_delayed_check_through_SQS()
    {
        await using var world = await CoverageWorldAsync(new() { ["Menus:CatalogCoverage:DelaySeconds"] = "3" });
        await world.ChangeWhileTheIndexLagsAsync(drain: true);
        Assert.False(await world.FlagAsync()); // the danger: live is out of date, and nothing says so yet

        await world.PollUntilAsync(world.FlagAsync);
        Assert.Equal(0, await world.DeadAsync());
    }

    [Fact]
    public async Task A_check_that_keeps_failing_starts_again_instead_of_ending_in_the_DLQ()
    {
        await using var world = await CoverageWorldAsync(new()
        {
            ["Menus:CatalogCoverage:DelaySeconds"] = "0",
            ["Menus:CatalogCoverage:RenewalDelaySeconds"] = "0",
        });
        world.Dynamo.FailHeaderReads = (world.MenuId, 7); // more than the five receives of one message
        await world.ChangeWhileTheIndexLagsAsync(drain: false);

        await world.PollUntilAsync(world.FlagAsync);
        Assert.Equal(0, world.Dynamo.FailHeaderReads!.Value.Times);
        Assert.Equal(0, await world.DeadAsync());
    }

    [Fact]
    public async Task A_check_that_never_succeeds_ends_visibly_in_the_DLQ()
    {
        await using var world = await CoverageWorldAsync(new()
        {
            ["Menus:CatalogCoverage:DelaySeconds"] = "0",
            ["Menus:CatalogCoverage:RenewalDelaySeconds"] = "0",
            ["Menus:CatalogCoverage:MaxRenewals"] = "1",
        });
        world.Dynamo.FailHeaderReads = (world.MenuId, int.MaxValue);
        await world.ChangeWhileTheIndexLagsAsync(drain: false);

        await world.PollUntilAsync(async () => await world.DeadAsync() == 1);
        Assert.Equal(int.MaxValue - 10, world.Dynamo.FailHeaderReads!.Value.Times); // two messages with five receives each
    }

    [Fact]
    public async Task The_event_is_not_acknowledged_until_the_check_was_sent()
    {
        await using var world = await CoverageWorldAsync(new() { ["Menus:CatalogCoverage:DelaySeconds"] = "0" });
        world.Delayed.Failures = 2;
        await world.ChangeWhileTheIndexLagsAsync(drain: false);

        await world.PollUntilAsync(world.FlagAsync);
        Assert.Equal(0, world.Delayed.Failures);
    }

    [Fact]
    public async Task A_new_item_that_is_placed_and_published_before_the_check_is_not_a_false_alarm()
    {
        await WithLanesAsync(1, async lanes =>
        {
            var (lane, w) = lanes[0];
            var menu = await MenuAsync(w, w.Downtown);
            var item = await w.Owner.CreateCatalogItemAsync(lane.Tenant, name: "Brand new");
            await lane.HandleAsync(CatalogEvents.ItemChanged, JsonSerializer.Serialize(new ItemChangedEvent(item, 1), Json));
            var (check, delay) = Assert.Single(host.Delayed.Held[lane.Tenant]);
            Assert.Equal(TimeSpan.FromSeconds(60), delay);

            Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{menu.Section2}/items", lane.Tenant,
                new { itemId = item, draftVersion = await DraftVersionAsync(w, menu.Id) })).StatusCode);
            await lane.PublishQuietlyAsync(menu);
            await lane.HandleAsync(check.Type, JsonSerializer.Serialize(check.Payload, Json));
            Assert.False(await lane.FlagAsync(menu.Id));
        });
    }

    [Theory]
    [InlineData(TenantStatuses.Suspended, true)] // it may come back: the menu must be flagged by then
    [InlineData(TenantStatuses.Deleting, false)]
    public async Task The_check_runs_for_a_suspended_tenant_and_not_for_one_being_deleted(string status, bool flagged)
    {
        await WithLanesAsync(1, async lanes =>
        {
            var (lane, w) = lanes[0];
            var menu = await MenuAsync(w, w.Downtown);
            await lane.PublishQuietlyAsync(menu);
            host.Dynamo.HiddenFromIndex[menu.Id] = true;
            await lane.HandleAsync(CatalogEvents.ItemChanged, JsonSerializer.Serialize(new ItemChangedEvent(menu.Item1, 2), Json));
            var (check, _) = Assert.Single(host.Delayed.Held[lane.Tenant]);
            await TestDb.SetTenantStatusAsync(db, lane.Tenant, status);

            await lane.HandleAsync(check.Type, JsonSerializer.Serialize(check.Payload, Json));
            Assert.Equal(flagged, await lane.FlagAsync(menu.Id));
        });
    }

    // ---- crashes ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(PublishJobStep.AfterClaim, false)]
    [InlineData(PublishJobStep.AfterClaim, true)]
    [InlineData(PublishJobStep.AfterSourceRead, false)]
    [InlineData(PublishJobStep.AfterSourceRead, true)]
    [InlineData(PublishJobStep.BeforeSnapshotPut, false)]
    [InlineData(PublishJobStep.BeforeSnapshotPut, true)]
    [InlineData(PublishJobStep.BeforeCommit, false)]
    [InlineData(PublishJobStep.BeforeCommit, true)]
    [InlineData(PublishJobStep.AfterCommit, false)]
    [InlineData(PublishJobStep.AfterCommit, true)]
    public async Task A_crash_at_any_job_step_publishes_once_and_keeps_the_flag_right(PublishJobStep crashAt, bool changedWhileDown)
    {
        await WithLanesAsync(1, async lanes =>
        {
            var (lane, w) = lanes[0];
            var menu = await MenuAsync(w, w.Downtown);
            var job = await RequestAsync(w, menu.Id);
            host.Observer.OnStep = (step, _) => step == crashAt ? throw new SimulatedCrashException() : Task.CompletedTask;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => RunJobAsync(host.Worker, lane.Tenant, menu.Id, job.JobId));
            host.Observer.OnStep = null;
            if (changedWhileDown)
            {
                Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{menu.Item1}", lane.Tenant,
                    CatalogBodies.Item("Changed", version: 1))).StatusCode);
                await lane.HandleAsync(CatalogEvents.ItemChanged, JsonSerializer.Serialize(new ItemChangedEvent(menu.Item1, 2), Json));
            }

            host.Clock.Advance(TimeSpan.FromMinutes(6)); // the dead worker's lease ends
            await RunJobAsync(host.Worker, lane.Tenant, menu.Id, job.JobId);
            await RunJobAsync(host.Worker, lane.Tenant, menu.Id, job.JobId); // and one more redelivery

            var (type, body) = (await lane.PublicationEventAsync(job.JobId))!.Value; // exactly one event
            await lane.HandleAsync(type, body);
            Assert.Single((await ItemsAsync(lane.Tenant)).Keys, k => k.Contains("|VER#", StringComparison.Ordinal));
            Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, job.JobId)).Status);

            // Only a change after the commit is missing from the live menu.
            var missing = changedWhileDown && crashAt == PublishJobStep.AfterCommit;
            var live = await RaceLane.SnapshotAsync((await lane.CurrentAsync(menu))!);
            Assert.Equal(changedWhileDown && !missing, live.Contains("\"Changed\"", StringComparison.Ordinal));
            Assert.Equal(missing, await lane.FlagAsync(menu.Id));
        });
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task A_relay_crash_between_the_commit_and_the_send_loses_nothing_and_a_second_send_changes_nothing(bool afterSend, int copies)
    {
        await WithLanesAsync(1, async lanes =>
        {
            var (lane, w) = lanes[0];
            var menu = await MenuAsync(w, w.Downtown);
            await SettleAsync(host.Worker, lane.Tenant);
            var job = await RequestAsync(w, menu.Id);
            await RunJobAsync(host.Worker, lane.Tenant, menu.Id, job.JobId);

            host.Dynamo.RelayCrash = (lane.Tenant, afterSend);
            await Assert.ThrowsAsync<SimulatedCrashException>(async () =>
            {
                for (var pass = 0; pass < 50; pass++) // other tests' leftovers may come first
                {
                    await host.Worker.RelayDynamoAsync();
                }
            });
            await RelayDynamoUntilSentAsync(host.Worker, lane.Tenant);
            Assert.Equal(copies, await CommitMessagesInQueueAsync(lane.Tenant));

            await SettleAsync(host.Worker, lane.Tenant);
            var header = await lane.HeaderAsync(menu.Id);
            Assert.Equal((false, "1"), (header["hasUnpublishedChanges"].BOOL == true, header["publicationRevision"].N));
            Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu.Id, job.JobId)).Status);
            Assert.Single((await ItemsAsync(lane.Tenant)).Keys, k => k.Contains("|VER#", StringComparison.Ordinal));
            Assert.Equal((menu.Id, 1L), (await ManifestLab.FileAsync(lane.Tenant, w.Downtown))!.Menus.Single());
        });
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    private async Task<IReadOnlyList<RaceResult>> RunAllAsync(IReadOnlyList<string> schedules, RaceSetup setup)
    {
        Assert.NotEmpty(schedules);
        var results = new ConcurrentBag<RaceResult>();
        await WithLanesAsync(Math.Min(Lanes, schedules.Count), async lanes =>
        {
            host.Observer.OnStep = (step, jobId) => _runs.TryGetValue(jobId, out var run) ? run.OnStepAsync(step) : Task.CompletedTask;
            var queue = new ConcurrentQueue<string>(schedules);
            await Task.WhenAll(lanes.Select(l => Task.Run(async () =>
            {
                while (queue.TryDequeue(out var schedule))
                {
                    results.Add(await l.Lane.RunAsync(schedule, setup));
                }
            }, Ct)));
        });

        Assert.Equal(schedules.Order(StringComparer.Ordinal), results.Select(r => r.Schedule).Order(StringComparer.Ordinal)); // all of them ran
        var failed = results.Where(r => r.Problem is not null).OrderBy(r => r.Schedule, StringComparer.Ordinal).ToList();
        Assert.True(failed.Count == 0, $"{failed.Count} of {results.Count} orderings failed ({setup}):\n"
            + string.Join('\n', failed.Take(10).Select(f => $"{f.Schedule}: {f.Problem}")));
        return [.. results];
    }

    private async Task WithLanesAsync(int count, Func<List<(RaceLane Lane, PublishWorld World)>, Task> test)
    {
        host.Reset();
        var lanes = new List<(RaceLane Lane, PublishWorld World)>();
        for (var i = 0; i < count; i++)
        {
            var world = await WorldAsync(db, host.Api);
            host.Delayed.Held[world.Tenant] = new();
            lanes.Add((new RaceLane(host, world, _runs), world));
        }

        try
        {
            await test(lanes);
        }
        finally
        {
            host.Reset();
            foreach (var (lane, _) in lanes)
            {
                await lane.PurgeAsync();
            }
        }
    }

    /// <summary>Distinct SQS copies of the tenant's commit event that are visible now. Every look counts as a receive, and the fifth failed one is the last.</summary>
    private async Task<int> CommitMessagesInQueueAsync(Guid tenant)
    {
        var url = await host.Worker.QueueUrlAsync(QueueNames.Events);
        var copies = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 3; i++)
        {
            copies.UnionWith((await host.Worker.PeekAsync(url, waitSeconds: 0))
                .Where(m => WorkerHarness.IsForTenant(m, tenant) && m.MessageAttributes[MessageAttributes.Type].StringValue == PublishingEvents.MenuPublicationCommitted)
                .Select(m => m.MessageId));
        }

        return copies.Count;
    }

    private async Task<CoverageWorld> CoverageWorldAsync(Dictionary<string, string?> settings)
    {
        host.Reset();
        var dynamo = new DynamoScript();
        var delayed = new DelayedMessages();
        var worker = await WorkerHarness.CreateAsync(db, LocalStackFixture.Current, services =>
        {
            DynamoScriptProxy.Install(services, dynamo);
            DelayedMessages.Install(services, delayed);
        }, settings);
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown);
        await SettleAsync(worker, w.Tenant);
        var job = await RequestAsync(w, menu.Id);
        await SettleAsync(worker, w.Tenant);
        Assert.Equal(JobStatuses.Live, (await JobAsync(w, menu.Id, job.JobId)).Status);
        return new CoverageWorld(worker, w, menu, dynamo, delayed, new RaceLane(host, w, _runs));
    }

    /// <summary>A published menu and a worker of its own, with real queues and a lagging index.</summary>
    private sealed class CoverageWorld(WorkerHarness worker, PublishWorld w, RouteMenu menu, DynamoScript dynamo, DelayedMessages delayed, RaceLane lane) : IAsyncDisposable
    {
        public Guid MenuId => menu.Id;

        public DynamoScript Dynamo => dynamo;

        public DelayedMessages Delayed => delayed;

        public Task<bool> FlagAsync() => lane.FlagAsync(menu.Id);

        public async Task<int> DeadAsync()
        {
            var (visible, inFlight) = await worker.CountAsync(await worker.DeadLetterUrlAsync(QueueNames.Events));
            return visible + inFlight;
        }

        public async Task ChangeWhileTheIndexLagsAsync(bool drain)
        {
            Assert.False(await FlagAsync());
            dynamo.HiddenFromIndex[menu.Id] = true;
            Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{menu.Item1}", w.Tenant,
                CatalogBodies.Item("Changed", version: 1))).StatusCode);
            await RelayDynamoUntilSentAsync(worker, w.Tenant);
            if (drain)
            {
                Assert.True(await worker.PollAsync(QueueNames.Events) >= 1);
            }
        }

        public async Task PollUntilAsync(Func<Task<bool>> condition)
        {
            for (var poll = 0; poll < 40; poll++)
            {
                if (await condition())
                {
                    return;
                }

                await worker.PollAsync(QueueNames.Events);
            }

            Assert.Fail("Still not there after 40 polls.");
        }

        public async ValueTask DisposeAsync()
        {
            await lane.PurgeAsync();
            await worker.DisposeAsync();
        }
    }
}
