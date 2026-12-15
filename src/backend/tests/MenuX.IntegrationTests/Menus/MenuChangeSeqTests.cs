using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using MenuX.Catalog.Contracts;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.Menus.Application;
using MenuX.Menus.Contracts;
using MenuX.Menus.Domain;
using MenuX.Menus.Endpoints;
using MenuX.Menus.Infrastructure;
using MenuX.Publishing.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MenuX.IntegrationTests.Menus;

/// <summary>
/// Protected test group, consistency (doc 10 §12.2 item 4; slice 5b; D5-2, D5-10, D5-15, D5-16): the menu
/// header's <c>changeSeq</c> counts every source change; the flag is cleared only through the one conditional
/// path (<c>changeSeq = sourceChangeSeq</c> and <c>publicationRevision ≤ pointerRevision</c>); ROLLBACK and
/// UNPUBLISH set it only if newer; the Menus read for publishing is one draft state or nothing; a transient
/// transaction conflict is never an editor <c>409</c>. The step-controlled publish-race and every-ordering
/// tests come with the publish job in 5e and are not replaced by these.
/// </summary>
public sealed class MenuChangeSeqTests(PostgresFixture db, MenuChangeSeqTests.Host host) : IClassFixture<MenuChangeSeqTests.Host>, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PostgresFixture _db = db;
    private readonly TestReadObserver _observer = host.Observer;
    private readonly ApiFactory _api = host.Api;

    /// <summary>Tests of a class run one at a time; a watch never outlives its test.</summary>
    public void Dispose() => _observer.Stop();

    /// <summary>
    /// One API host for the whole class (each host has its own connection pool): the read observer and a
    /// query page size of 2, so a small menu is read in many pages.
    /// </summary>
    public sealed class Host : IDisposable
    {
        public Host(PostgresFixture db)
        {
            Api = new ApiFactory(db, services =>
            {
                services.AddSingleton<IMenuPublishReadObserver>(Observer);
                services.Configure<MenuReadOptions>(o => o.QueryPageSize = 2);
            });
        }

        internal TestReadObserver Observer { get; } = new();

        public ApiFactory Api { get; }

        public void Dispose() => Api.Dispose();
    }

    // ---- changeSeq on draft edits ---------------------------------------------------------------------

    [Fact]
    public void Every_menu_changing_route_is_covered()
    {
        Assert.Equal(
            MenuChangeRoutes.RegisteredChangeRoutes(_api.Services).Order(StringComparer.Ordinal),
            MenuChangeRoutes.Routes.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Every_draft_edit_adds_exactly_one_to_changeSeq_and_sets_the_flag()
    {
        var w = await WorldAsync("every-route");
        var failures = new List<string>();
        foreach (var (route, body) in MenuChangeRoutes.Routes)
        {
            var menu = await MenuAsync(w);
            if (route.EndsWith("/restore", StringComparison.Ordinal))
            {
                menu = menu with { DraftVersion = await ArchiveAsync(w, menu) }; // restore must change something
            }

            await ResetFlagAsync(w.Tenant, menu.Id);
            var before = await HeaderAsync(w.Tenant, menu.Id);
            var payload = route.EndsWith("/locations", StringComparison.Ordinal)
                ? new { locationIds = new[] { w.Location }, draftVersion = menu.DraftVersion }
                : body(menu);
            var response = await MenuChangeRoutes.SendAsync(w.Owner, w.Tenant, route, menu, payload);
            var after = await HeaderAsync(w.Tenant, menu.Id);
            if (response.StatusCode != HttpStatusCode.OK
                || Long(after, "changeSeq") != Long(before, "changeSeq") + 1
                || !after["hasUnpublishedChanges"].BOOL.GetValueOrDefault()
                || Long(after, "draftVersion") != menu.DraftVersion + 1)
            {
                failures.Add($"{route}: {(int)response.StatusCode}, changeSeq {Long(before, "changeSeq")} → {Long(after, "changeSeq")}, " +
                    $"flag {after["hasUnpublishedChanges"].BOOL}, draftVersion {Long(after, "draftVersion")}");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task A_new_menu_starts_at_changeSeq_0_and_each_edit_adds_1()
    {
        var w = await WorldAsync("create");
        var created = await w.Owner.SendAsync(HttpMethod.Post, "/api/menus", w.Tenant, new { name = MenuChangeRoutes.Text("Fresh") });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var menu = (await created.Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!;
        var header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.Equal("0", header["changeSeq"].N); // written explicitly, not missing
        Assert.Equal(0, Long(header, "publishedChangeSeq"));
        Assert.Equal(0, Long(header, "publicationRevision"));

        var built = await MenuAsync(w); // create + 3 edits
        Assert.Equal(3, Long(await HeaderAsync(w.Tenant, built.Id), "changeSeq"));
    }

    [Fact]
    public async Task No_op_and_refused_requests_leave_changeSeq_unchanged()
    {
        var w = await WorldAsync("refused");
        var menu = await MenuAsync(w);
        await ResetFlagAsync(w.Tenant, menu.Id);
        var before = Snapshot(await HeaderAsync(w.Tenant, menu.Id));

        async Task Expect(HttpStatusCode status, string label, Task<HttpResponseMessage> request)
        {
            var response = await request;
            Assert.True(response.StatusCode == status, $"{label}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
            Assert.True(before == Snapshot(await HeaderAsync(w.Tenant, menu.Id)), $"{label} changed the header");
        }

        var url = $"/api/menus/{menu.Id}";
        await Expect(HttpStatusCode.OK, "restore an active menu (no-op)",
            w.Owner.SendAsync(HttpMethod.Post, $"{url}/restore", w.Tenant, new { draftVersion = menu.DraftVersion }));
        await Expect(HttpStatusCode.OK, "sold-out to its current value (no-op)",
            w.Owner.SendAsync(HttpMethod.Put, $"{url}/sections/{menu.Section1}/items/{menu.Item1}/sold-out", w.Tenant,
                new { soldOut = false, draftVersion = menu.DraftVersion }));
        await Expect(HttpStatusCode.BadRequest, "400 no draftVersion",
            w.Owner.SendAsync(HttpMethod.Put, url, w.Tenant, new { name = MenuChangeRoutes.Text("X") }));
        await Expect(HttpStatusCode.Forbidden, "403 location-limited member, no-location menu",
            w.Limited.SendAsync(HttpMethod.Put, url, w.Tenant, new { name = MenuChangeRoutes.Text("X"), draftVersion = menu.DraftVersion }));
        await Expect(HttpStatusCode.NotFound, "404 unknown section",
            w.Owner.SendAsync(HttpMethod.Put, $"{url}/sections/{Guid.CreateVersion7()}", w.Tenant, new { name = MenuChangeRoutes.Text("X"), draftVersion = menu.DraftVersion }));
        await Expect(HttpStatusCode.Conflict, "409 stale draftVersion",
            w.Owner.SendAsync(HttpMethod.Put, url, w.Tenant, new { name = MenuChangeRoutes.Text("X"), draftVersion = menu.DraftVersion - 1 }));
    }

    [Fact]
    public async Task An_edit_from_a_stale_header_copy_never_overwrites_the_counters()
    {
        // Lost-update checks (D5-2, D5-15): the handlers write the header without touching META, so the M3
        // check can't see them; UpdateHeader must ADD changeSeq and never SET a counter from its copy.
        var w = await WorldAsync("stale-copy");
        var menu = await MenuAsync(w);
        await using var scope = Scope(w.Tenant);
        var store = scope.ServiceProvider.GetRequiredService<MenuStore>();
        var seq = Long(await HeaderAsync(w.Tenant, menu.Id), "changeSeq");

        // changeSeq: the catalog handler adds 1 after the editor's read; the editor's commit adds 1 more.
        var stale = (await store.GetDraftAsync(menu.Id, Ct))!;
        Assert.True(await store.MarkCatalogChangedAsync(menu.Id, Ct));
        await CommitStaleAsync(store, stale, "Edit 1");
        Assert.Equal(seq + 2, Long(await HeaderAsync(w.Tenant, menu.Id), "changeSeq"));

        // publishedChangeSeq and publicationRevision: a clear after the editor's read survives the commit.
        stale = (await store.GetDraftAsync(menu.Id, Ct))!;
        Assert.True(await store.ClearUnpublishedAsync(menu.Id, seq + 2, 5, Ct));
        await CommitStaleAsync(store, stale, "Edit 2");
        var header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.Equal(seq + 3, Long(header, "changeSeq"));
        Assert.Equal(seq + 2, Long(header, "publishedChangeSeq"));
        Assert.Equal(5, Long(header, "publicationRevision"));
        Assert.True(header["hasUnpublishedChanges"].BOOL); // the stale copy said false; an edit always sets true

        // A ROLLBACK after the editor's read survives too.
        stale = (await store.GetDraftAsync(menu.Id, Ct))!;
        Assert.True(await store.MarkPublicationChangedAsync(menu.Id, 6, Ct));
        await CommitStaleAsync(store, stale, "Edit 3");
        header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.Equal(6, Long(header, "publicationRevision"));
        Assert.Equal(seq + 2, Long(header, "publishedChangeSeq"));
        Assert.Equal(seq + 4, Long(header, "changeSeq"));

        // And an HTTP edit or catalog event after a clear keeps both publication counters.
        Assert.True(await store.ClearUnpublishedAsync(menu.Id, seq + 4, 7, Ct));
        await RenameAsync(w, menu.Id, "Edit 4");
        Assert.True(await store.MarkCatalogChangedAsync(menu.Id, Ct));
        header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.Equal((seq + 6, seq + 4, 7L), (Long(header, "changeSeq"), Long(header, "publishedChangeSeq"), Long(header, "publicationRevision")));
        Assert.True(header["hasUnpublishedChanges"].BOOL);
    }

    // ---- catalog change events (F3 with D5-2) ---------------------------------------------------------

    [Fact]
    public async Task A_catalog_event_adds_one_and_sets_the_flag_without_touching_the_draft()
    {
        var w = await WorldAsync("catalog");
        var menu = await MenuAsync(w);
        await ResetFlagAsync(w.Tenant, menu.Id);
        var before = await HeaderAsync(w.Tenant, menu.Id);
        var meta = await MetaAsync(w.Tenant, menu.Id);

        await HandleCatalogAsync(w.Tenant, menu.Item1);
        var after = await HeaderAsync(w.Tenant, menu.Id);
        Assert.Equal(Long(before, "changeSeq") + 1, Long(after, "changeSeq"));
        Assert.True(after["hasUnpublishedChanges"].BOOL);
        Assert.Equal(Long(before, "draftVersion"), Long(after, "draftVersion"));
        Assert.Equal(Snapshot(meta), Snapshot(await MetaAsync(w.Tenant, menu.Id)));

        // The editor's version is still current: no 409 caused by the catalog change.
        Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}", w.Tenant,
            new { name = MenuChangeRoutes.Text("Still mine"), draftVersion = menu.DraftVersion })).StatusCode);

        // A duplicate delivery adds 1 again (the safe side: a clear captured before it fails).
        var seq = Long(await HeaderAsync(w.Tenant, menu.Id), "changeSeq");
        await HandleCatalogAsync(w.Tenant, menu.Item1);
        await HandleCatalogAsync(w.Tenant, menu.Item1);
        Assert.Equal(seq + 2, Long(await HeaderAsync(w.Tenant, menu.Id), "changeSeq"));
    }

    [Fact]
    public async Task Header_updates_never_create_a_menu()
    {
        var w = await WorldAsync("no-create");
        var missing = Guid.CreateVersion7();
        await using var scope = Scope(w.Tenant);
        var store = scope.ServiceProvider.GetRequiredService<MenuStore>();
        Assert.False(await store.MarkCatalogChangedAsync(missing, Ct));
        Assert.False(await store.ClearUnpublishedAsync(missing, 0, 1, Ct));
        Assert.False(await store.MarkPublicationChangedAsync(missing, 1, Ct));
        await HandlePublicationAsync(w.Tenant, Committed(missing, PublicationTypes.Publish, 1, 0));
        await HandlePublicationAsync(w.Tenant, Committed(missing, PublicationTypes.Unpublish, 2, null));
        await HandlePublicationAsync(w.Tenant, Unchanged(missing, 3, 0), PublishingEvents.MenuPublishUnchanged);
        Assert.Empty(await HeaderAsync(w.Tenant, missing));
        Assert.Empty(await MetaAsync(w.Tenant, missing));
    }

    [Fact]
    public async Task A_legacy_header_without_counters_reads_as_0()
    {
        var w = await WorldAsync("legacy");
        var menu = await MenuAsync(w);
        await RemoveCountersAsync(w.Tenant, menu.Id);
        await using var scope = Scope(w.Tenant);
        var store = scope.ServiceProvider.GetRequiredService<MenuStore>();
        var header = (await store.GetHeaderAsync(menu.Id, Ct))!;
        Assert.Equal((0L, 0L, 0L), (header.ChangeSeq, header.PublishedChangeSeq, header.PublicationRevision));

        // Clear with s = 0 works on a missing changeSeq (and sets the publication counters).
        Assert.True(await store.ClearUnpublishedAsync(menu.Id, 0, 1, Ct));
        var cleared = await HeaderAsync(w.Tenant, menu.Id);
        Assert.False(cleared["hasUnpublishedChanges"].BOOL);
        Assert.False(cleared.ContainsKey("changeSeq"));
        Assert.Equal((0L, 1L), (Long(cleared, "publishedChangeSeq"), Long(cleared, "publicationRevision")));

        // An edit on a missing changeSeq starts at 1; so does a catalog event.
        await RemoveCountersAsync(w.Tenant, menu.Id);
        await RenameAsync(w, menu.Id, "Legacy edit");
        Assert.Equal("1", (await HeaderAsync(w.Tenant, menu.Id))["changeSeq"].N);
        await RemoveCountersAsync(w.Tenant, menu.Id);
        await HandleCatalogAsync(w.Tenant, menu.Item1);
        Assert.Equal("1", (await HeaderAsync(w.Tenant, menu.Id))["changeSeq"].N);

        // A legacy header without publicationRevision accepts a ROLLBACK at any revision.
        await RemoveCountersAsync(w.Tenant, menu.Id);
        Assert.True(await store.MarkPublicationChangedAsync(menu.Id, 1, Ct));
    }

    // ---- the consistent read for publishing (D5-16) ---------------------------------------------------

    [Fact]
    public async Task An_edit_between_query_pages_is_never_returned_as_a_mixed_draft()
    {
        // Page size 2: page 1 = META + the item's placement in the lower section. The observer then moves the
        // item to the higher section, whose placement a later page returns: read without the final META
        // check, the item would be there twice — a mixed state of two drafts.
        var w = await WorldAsync("pages");
        var menu = await MenuAsync(w);
        var (low, high) = string.CompareOrdinal(menu.Section1.ToString("D"), menu.Section2.ToString("D")) < 0
            ? (menu.Section1, menu.Section2)
            : (menu.Section2, menu.Section1);
        if (low != menu.Section1)
        {
            await MoveItemAsync(w, menu.Id, menu.Section1, menu.Item1, low);
        }

        var steps = new List<PublishReadStep>();
        _observer.Watch(menu.Id, async step =>
        {
            steps.Add(step);
            if (step is { Attempt: 1, Kind: PublishReadStepKind.AfterPage, Page: 1 })
            {
                await MoveItemAsync(w, menu.Id, low, menu.Item1, high);
            }
        });

        var read = await ReadAsync(w.Tenant, menu.Id);
        Assert.Equal(PublishReadOutcome.Found, read.Outcome);
        Assert.Equal(2, read.Attempts);
        Assert.Contains(steps, s => s is { Attempt: 1, Kind: PublishReadStepKind.AfterPage, Page: > 1 }); // the query had more pages
        var placed = read.Draft!.Placements.Where(p => p.ItemId == menu.Item1).ToList();
        Assert.Equal([high], placed.Select(p => p.SectionId));
        Assert.Equal(await CanonicalDraftAsync(w.Tenant, menu.Id), Canonical(read.Draft));
    }

    [Theory]
    [InlineData(PublishReadStepKind.AfterFirstMeta, 0)]
    [InlineData(PublishReadStepKind.AfterHeader, 0)]
    [InlineData(PublishReadStepKind.AfterPage, 1)]
    [InlineData(PublishReadStepKind.AfterPage, 2)]
    [InlineData(PublishReadStepKind.BeforeSecondMeta, 0)]
    public async Task An_edit_at_any_point_of_the_read_is_retried_and_the_result_is_one_draft_state(PublishReadStepKind kind, int page)
    {
        var w = await WorldAsync($"point-{kind}-{page}");
        var menu = await MenuAsync(w);
        var edited = false;
        _observer.Watch(menu.Id, async step =>
        {
            if (step.Attempt == 1 && step.Kind == kind && step.Page == page)
            {
                edited = true;
                await RenameAsync(w, menu.Id, $"Edited at {kind} {page}");
                await MoveItemAsync(w, menu.Id, menu.Section1, menu.Item1, menu.Section2);
            }
        });

        var read = await ReadAsync(w.Tenant, menu.Id);
        Assert.True(edited, "the step was reached");
        Assert.Equal(PublishReadOutcome.Found, read.Outcome);
        Assert.Equal(2, read.Attempts);
        Assert.Equal(menu.DraftVersion + 2, read.Draft!.Version);
        Assert.Equal(await CanonicalDraftAsync(w.Tenant, menu.Id), Canonical(read.Draft));
        Assert.Equal(Long(await HeaderAsync(w.Tenant, menu.Id), "changeSeq"), read.Draft.Header.ChangeSeq);
    }

    [Fact]
    public async Task A_draft_that_keeps_changing_is_unstable_never_found()
    {
        var w = await WorldAsync("unstable");
        var menu = await MenuAsync(w);
        var edits = 0;
        _observer.Watch(menu.Id, async step =>
        {
            if (step.Kind == PublishReadStepKind.AfterHeader)
            {
                await RenameAsync(w, menu.Id, $"Edit {++edits}");
            }
        });

        var read = await ReadAsync(w.Tenant, menu.Id);
        Assert.Equal(PublishReadOutcome.Unstable, read.Outcome);
        Assert.Null(read.Draft);
        Assert.Equal(MenuStore.PublishReadAttempts, edits);

        // The same through the contract Publishing uses.
        _observer.Watch(menu.Id, async step =>
        {
            if (step.Kind == PublishReadStepKind.AfterHeader)
            {
                await RenameAsync(w, menu.Id, $"Edit {++edits}");
            }
        });
        await using var scope = Scope(w.Tenant);
        var api = scope.ServiceProvider.GetRequiredService<IMenuPublishSourceApi>();
        var result = await api.ReadForPublishAsync(menu.Id, Ct);
        _observer.Stop();
        Assert.Equal(MenuPublishSourceOutcome.Unstable, result.Outcome);
        Assert.Null(result.Source);
    }

    [Fact]
    public async Task A_catalog_change_during_the_read_keeps_the_captured_sourceChangeSeq_so_the_clear_fails()
    {
        // The catalog event doesn't touch META (no retry), but it comes after the header read: the captured
        // changeSeq is the older one, and the publish that used it can't clear the flag (D5-2).
        var w = await WorldAsync("catalog-during");
        var menu = await MenuAsync(w);
        var seq = Long(await HeaderAsync(w.Tenant, menu.Id), "changeSeq");
        _observer.Watch(menu.Id, async step =>
        {
            if (step is { Attempt: 1, Kind: PublishReadStepKind.BeforeSecondMeta })
            {
                await HandleCatalogAsync(w.Tenant, menu.Item1);
            }
        });

        var read = await ReadAsync(w.Tenant, menu.Id);
        Assert.Equal(PublishReadOutcome.Found, read.Outcome);
        Assert.Equal(1, read.Attempts);
        Assert.Equal(seq, read.Draft!.Header.ChangeSeq);

        await HandlePublicationAsync(w.Tenant, Committed(menu.Id, PublicationTypes.Publish, 1, read.Draft.Header.ChangeSeq));
        var header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.True(header["hasUnpublishedChanges"].BOOL);
        Assert.Equal(seq + 1, Long(header, "changeSeq"));
    }

    [Fact]
    public async Task The_publish_source_api_returns_the_draft_and_not_found_for_missing_or_other_tenants_menus()
    {
        var w = await WorldAsync("api");
        var menu = await MenuAsync(w);
        var other = await WorldAsync("api-other");

        await using (var scope = Scope(w.Tenant))
        {
            var api = scope.ServiceProvider.GetRequiredService<IMenuPublishSourceApi>();
            var result = await api.ReadForPublishAsync(menu.Id, Ct);
            Assert.Equal(MenuPublishSourceOutcome.Found, result.Outcome);
            var source = result.Source!;
            Assert.Equal((menu.Id, menu.DraftVersion, 3L, "draft"), (source.MenuId, source.DraftVersion, source.SourceChangeSeq, source.Status));
            Assert.Equal(["Mains", "Sides"], source.Sections.Select(s => s.Name["en-US"]));
            Assert.Equal([(menu.Section1, menu.Item1)], source.Placements.Select(p => (p.SectionId, p.ItemId)));
            Assert.Equal(MenuPublishSourceOutcome.NotFound, (await api.ReadForPublishAsync(Guid.CreateVersion7(), Ct)).Outcome);
        }

        await using (var scope = Scope(other.Tenant))
        {
            var api = scope.ServiceProvider.GetRequiredService<IMenuPublishSourceApi>();
            Assert.Equal(MenuPublishSourceOutcome.NotFound, (await api.ReadForPublishAsync(menu.Id, Ct)).Outcome);
        }
    }

    // ---- publication events (D5-2, D5-10, D5-15) ------------------------------------------------------

    [Theory]
    [InlineData(PublishingEvents.MenuPublicationCommitted)]
    [InlineData(PublishingEvents.MenuPublishUnchanged)]
    public async Task A_publish_or_unchanged_clears_the_flag_only_without_a_change_since(string type)
    {
        var w = await WorldAsync($"clear-{type}");
        var menu = await MenuAsync(w);
        var seq = Long(await HeaderAsync(w.Tenant, menu.Id), "changeSeq");
        var revision = 0L;
        string Event(long s) => type == PublishingEvents.MenuPublicationCommitted
            ? Committed(menu.Id, PublicationTypes.Publish, ++revision, s)
            : Unchanged(menu.Id, ++revision, s);

        // Matching changeSeq: cleared, and the publication counters are set.
        await HandlePublicationAsync(w.Tenant, Event(seq), type);
        var header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.False(header["hasUnpublishedChanges"].BOOL);
        Assert.Equal((seq, seq, 1L), (Long(header, "changeSeq"), Long(header, "publishedChangeSeq"), Long(header, "publicationRevision")));

        // Duplicate delivery of the same event: same result.
        await HandlePublicationAsync(w.Tenant, type == PublishingEvents.MenuPublicationCommitted
            ? Committed(menu.Id, PublicationTypes.Publish, 1, seq) : Unchanged(menu.Id, 1, seq), type);
        Assert.Equal(Snapshot(header), Snapshot(await HeaderAsync(w.Tenant, menu.Id)));

        // A source change since the snapshot (edit or catalog event): stays true.
        await RenameAsync(w, menu.Id, "Changed after the build");
        await HandlePublicationAsync(w.Tenant, Event(seq), type);
        header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.True(header["hasUnpublishedChanges"].BOOL);
        Assert.Equal((seq + 1, seq, 1L), (Long(header, "changeSeq"), Long(header, "publishedChangeSeq"), Long(header, "publicationRevision")));

        await HandleCatalogAsync(w.Tenant, menu.Item1);
        await HandlePublicationAsync(w.Tenant, Event(seq + 1), type);
        Assert.True((await HeaderAsync(w.Tenant, menu.Id))["hasUnpublishedChanges"].BOOL);

        // A build that captured the current changeSeq clears it.
        await HandlePublicationAsync(w.Tenant, Event(seq + 2), type);
        header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.False(header["hasUnpublishedChanges"].BOOL);
        Assert.Equal(seq + 2, Long(header, "publishedChangeSeq"));
    }

    [Fact]
    public async Task A_publish_commit_without_sourceChangeSeq_is_rejected_and_changes_nothing()
    {
        var w = await WorldAsync("no-seq");
        var menu = await MenuAsync(w);
        var before = Snapshot(await HeaderAsync(w.Tenant, menu.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HandlePublicationAsync(w.Tenant, Committed(menu.Id, PublicationTypes.Publish, 1, null)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HandlePublicationAsync(w.Tenant, Committed(menu.Id, "REPUBLISH", 1, 0)));
        Assert.Equal(before, Snapshot(await HeaderAsync(w.Tenant, menu.Id)));
    }

    [Theory]
    [InlineData(PublicationTypes.Rollback)]
    [InlineData(PublicationTypes.Unpublish)]
    public async Task Rollback_and_unpublish_set_the_flag_only_if_newer_and_never_clear_it(string publicationType)
    {
        var w = await WorldAsync($"mark-{publicationType}");
        var menu = await MenuAsync(w);
        var seq = Long(await HeaderAsync(w.Tenant, menu.Id), "changeSeq");
        await HandlePublicationAsync(w.Tenant, Committed(menu.Id, PublicationTypes.Publish, 1, seq));
        Assert.False((await HeaderAsync(w.Tenant, menu.Id))["hasUnpublishedChanges"].BOOL);

        await HandlePublicationAsync(w.Tenant, Committed(menu.Id, publicationType, 2, null));
        var header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.True(header["hasUnpublishedChanges"].BOOL);
        Assert.Equal((seq, seq, 2L), (Long(header, "changeSeq"), Long(header, "publishedChangeSeq"), Long(header, "publicationRevision")));

        // Duplicate and older: no change (it never clears and never moves the revision back).
        await ResetFlagAsync(w.Tenant, menu.Id);
        await HandlePublicationAsync(w.Tenant, Committed(menu.Id, publicationType, 2, null));
        await HandlePublicationAsync(w.Tenant, Committed(menu.Id, publicationType, 1, null));
        header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.False(header["hasUnpublishedChanges"].BOOL);
        Assert.Equal(2, Long(header, "publicationRevision"));
    }

    /// <summary>
    /// Handler-level publication orders (D5-15), each from a fresh menu. P = PUBLISH commit, U = UNCHANGED,
    /// R = ROLLBACK, X = UNPUBLISH; the number is the <c>pointerRevision</c>. Every PUBLISH and UNCHANGED captured
    /// the current changeSeq, so only the publication order decides. The full step-controlled job races and
    /// every-ordering tests are 5e's.
    /// </summary>
    [Theory]
    [InlineData("P1", false)]
    [InlineData("R2 P1", true)]           // the late older publish after a rollback must not clear
    [InlineData("P1 R2", true)]
    [InlineData("P1 R2 P3", false)]
    [InlineData("R2 P3 R2", false)]       // late duplicate rollback after a newer publish
    [InlineData("P3 R2 P1", false)]       // both late
    [InlineData("X2 U1", true)]           // an older UNCHANGED after an unpublish
    [InlineData("R2 U2", false)]          // UNCHANGED verified at the rollback's revision: clears
    [InlineData("P1 P1 R2 R2", true)]     // duplicates
    [InlineData("X3 R2 P1 U1", true)]
    [InlineData("P1 X2 P3 U3", false)]
    public async Task Publication_order_decides_the_flag(string sequence, bool expected)
    {
        var w = await WorldAsync($"order-{sequence.Replace(' ', '-')}");
        var menu = await MenuAsync(w);
        var seq = Long(await HeaderAsync(w.Tenant, menu.Id), "changeSeq");
        foreach (var step in sequence.Split(' '))
        {
            var revision = long.Parse(step[1..], CultureInfo.InvariantCulture);
            var (type, payload) = step[0] switch
            {
                'P' => (PublishingEvents.MenuPublicationCommitted, Committed(menu.Id, PublicationTypes.Publish, revision, seq)),
                'R' => (PublishingEvents.MenuPublicationCommitted, Committed(menu.Id, PublicationTypes.Rollback, revision, null)),
                'X' => (PublishingEvents.MenuPublicationCommitted, Committed(menu.Id, PublicationTypes.Unpublish, revision, null)),
                'U' => (PublishingEvents.MenuPublishUnchanged, Unchanged(menu.Id, revision, seq)),
                _ => throw new InvalidOperationException(step),
            };
            await HandlePublicationAsync(w.Tenant, payload, type);
        }

        var header = await HeaderAsync(w.Tenant, menu.Id);
        Assert.Equal(expected, header["hasUnpublishedChanges"].BOOL);
        Assert.Equal(seq, Long(header, "changeSeq")); // publication events never change the source counter
    }

    // ---- R1: transient conflicts are not editor conflicts (D5-16) -------------------------------------

    [Theory]
    [InlineData("TransactionConflict", 2, HttpStatusCode.OK)]
    [InlineData("TransactionConflict", 3, HttpStatusCode.ServiceUnavailable)]
    [InlineData("ConditionalCheckFailed", 1, HttpStatusCode.OK)] // a condition failed but META is unchanged: retried
    public async Task A_cancelled_transaction_without_a_version_change_is_retried_then_503(string code, int failures, HttpStatusCode expected)
    {
        var faults = new TransactionFaults();
        using var api = new ApiFactory(_db, services => services.AddSingleton(sp => FaultyDynamo.Wrap(
            DynamoClientFactory.Create(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DynamoOptions>>().Value), faults)));
        using var owner = await api.SignInAsync("r1-owner");
        var tenant = await owner.CreateTenantAsync();
        var item = await owner.CreateCatalogItemAsync(tenant);
        var menu = await MenuChangeRoutes.BuildAsync(owner, tenant, item, item, []);
        var before = Snapshot(await HeaderAsync(tenant, menu.Id));

        faults.Fail(code, failures);
        var response = await owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}", tenant,
            new { name = MenuChangeRoutes.Text("Retried"), draftVersion = menu.DraftVersion });
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        Assert.Equal(Math.Min(failures + 1, 3), faults.Attempts);
        var header = await HeaderAsync(tenant, menu.Id);
        if (expected == HttpStatusCode.OK)
        {
            Assert.Equal(menu.DraftVersion + 1, Long(header, "draftVersion"));
            Assert.Equal(4, Long(header, "changeSeq"));
        }
        else
        {
            Assert.Equal(before, Snapshot(header)); // nothing written
            Assert.DoesNotContain("currentVersion", body, StringComparison.Ordinal); // not an editor conflict
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    private sealed record World(Guid Tenant, Guid Location, Guid Item1, Guid Item2, ApiClient Owner, ApiClient Limited);

    private async Task<World> WorldAsync(string name)
    {
        var owner = await _api.SignInAsync($"changeseq-{name}-owner");
        var limited = await _api.SignInAsync($"changeseq-{name}-limited");
        var tenant = await owner.CreateTenantAsync();
        var location = await owner.CreateLocationAsync(tenant, "downtown");
        await TestDb.AddMemberAsync(_db, tenant, limited.UserId, TestDb.EditorRole, location);
        var item1 = await owner.CreateCatalogItemAsync(tenant, name: "Burger");
        var item2 = await owner.CreateCatalogItemAsync(tenant, name: "Fries");
        return new World(tenant, location, item1, item2, owner, limited);
    }

    private static Task<RouteMenu> MenuAsync(World w) => MenuChangeRoutes.BuildAsync(w.Owner, w.Tenant, w.Item1, w.Item2, []);

    private static async Task<long> ArchiveAsync(World w, RouteMenu menu)
    {
        var response = await w.Owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/archive", w.Tenant, new { draftVersion = menu.DraftVersion });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!.DraftVersion;
    }

    private static async Task<long> CurrentVersionAsync(World w, Guid menuId)
    {
        var response = await w.Owner.SendAsync(HttpMethod.Get, $"/api/menus/{menuId}", w.Tenant);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!.DraftVersion;
    }

    private static async Task RenameAsync(World w, Guid menuId, string name)
    {
        var response = await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menuId}", w.Tenant,
            new { name = MenuChangeRoutes.Text(name), draftVersion = await CurrentVersionAsync(w, menuId) });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task MoveItemAsync(World w, Guid menuId, Guid fromSection, Guid itemId, Guid toSection)
    {
        var response = await w.Owner.SendAsync(HttpMethod.Post, $"/api/menus/{menuId}/sections/{fromSection}/items/{itemId}/move", w.Tenant,
            new { toSectionId = toSection, draftVersion = await CurrentVersionAsync(w, menuId) });
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>A stale editor commit: the transaction ChangeAsync builds, from a draft read earlier.</summary>
    private static Task CommitStaleAsync(MenuStore store, MenuDraft stale, string name) =>
        store.CommitAsync(
        [
            store.BumpMeta(stale.Header.Id, stale.Version, DateTimeOffset.UtcNow),
            store.UpdateHeader(stale.Header with { Name = MenuChangeRoutes.Text(name), DraftVersion = stale.Version + 1 }),
        ], Ct);

    private AsyncServiceScope Scope(Guid tenant)
    {
        var scope = _api.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
        return scope;
    }

    private async Task<PublishRead> ReadAsync(Guid tenant, Guid menuId)
    {
        await using var scope = Scope(tenant);
        var read = await scope.ServiceProvider.GetRequiredService<MenuStore>().ReadPublishSourceAsync(menuId, Ct);
        _observer.Stop();
        return read;
    }

    private async Task<string> CanonicalDraftAsync(Guid tenant, Guid menuId)
    {
        await using var scope = Scope(tenant);
        return Canonical((await scope.ServiceProvider.GetRequiredService<MenuStore>().GetDraftAsync(menuId, Ct))!);
    }

    private static string Canonical(MenuDraft d) =>
        JsonSerializer.Serialize(new
        {
            d.Version,
            d.Header.Name,
            d.Header.Status,
            d.Header.DraftVersion,
            Sections = d.OrderedSections.Select(s => new { s.Id, s.Rank, s.Name }),
            Placements = d.Placements.OrderBy(p => p.SectionId).ThenBy(p => p.ItemId).Select(p => new { p.SectionId, p.ItemId, p.Rank, p.Hidden, p.SoldOut }),
        }, Json);

    private async Task HandleCatalogAsync(Guid tenant, Guid itemId)
    {
        await using var scope = Scope(tenant);
        var handler = new CatalogChangeHandler(
            scope.ServiceProvider.GetRequiredService<MenuStore>(), scope.ServiceProvider.GetRequiredService<ICatalogApi>(),
            NullLogger<CatalogChangeHandler>.Instance);
        await handler.HandleAsync(new InboundMessage(Guid.NewGuid(), QueueNames.Events, CatalogEvents.ItemChanged, tenant,
            JsonSerializer.Serialize(new ItemChangedEvent(itemId, 2), Json), 1), Ct);
    }

    private Task HandlePublicationAsync(Guid tenant, string payload) =>
        HandlePublicationAsync(tenant, payload, PublishingEvents.MenuPublicationCommitted);

    private async Task HandlePublicationAsync(Guid tenant, string payload, string type)
    {
        await using var scope = Scope(tenant);
        var handler = new PublicationEventsHandler(scope.ServiceProvider.GetRequiredService<MenuStore>(), NullLogger<PublicationEventsHandler>.Instance);
        await handler.HandleAsync(new InboundMessage(Guid.NewGuid(), QueueNames.Events, type, tenant, payload, 1), Ct);
    }

    private static string Committed(Guid menuId, string publicationType, long revision, long? sourceChangeSeq) =>
        JsonSerializer.Serialize(new MenuPublicationCommittedEvent(menuId, Guid.CreateVersion7(), publicationType, revision, revision, sourceChangeSeq), Json);

    private static string Unchanged(Guid menuId, long revision, long sourceChangeSeq) =>
        JsonSerializer.Serialize(new MenuPublishUnchangedEvent(menuId, Guid.CreateVersion7(), revision, revision, sourceChangeSeq), Json);

    private static DynamoItemKey HeaderKey(Guid tenant, Guid menuId) =>
        new(DynamoKeys.TenantPartition(tenant), DynamoKeys.Key("MENU", menuId.ToString("D")));

    private static DynamoItemKey MetaKey(Guid tenant, Guid menuId) =>
        new($"{DynamoKeys.TenantPartition(tenant)}#M#{menuId:D}", "META");

    private static Task<Dictionary<string, AttributeValue>> HeaderAsync(Guid tenant, Guid menuId) => GetAsync(HeaderKey(tenant, menuId));

    private static Task<Dictionary<string, AttributeValue>> MetaAsync(Guid tenant, Guid menuId) => GetAsync(MetaKey(tenant, menuId));

    private static async Task<Dictionary<string, AttributeValue>> GetAsync(DynamoItemKey key)
    {
        var response = await DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = DynamoDbFixture.Table(MenusTable.Name),
            Key = new Dictionary<string, AttributeValue> { ["PK"] = new(key.Pk), ["SK"] = new(key.Sk) },
            ConsistentRead = true,
        }, Ct);
        return response.Item ?? [];
    }

    /// <summary>Test setup only: puts the flag back to false outside the clear path (as the F3 tests do).</summary>
    private static async Task ResetFlagAsync(Guid tenant, Guid menuId)
    {
        await using var services = DynamoDbFixture.Current.Services();
        var writer = DynamoDbFixture.WriterFor(services, tenant);
        await writer.ExecuteAsync(writer.Update(MenusTable.Name, HeaderKey(tenant, menuId),
            new DynamoUpdate().Set("hasUnpublishedChanges", new AttributeValue { BOOL = false })), Ct);
    }

    /// <summary>Test setup only: a header as written before slice 5b (no counters).</summary>
    private static async Task RemoveCountersAsync(Guid tenant, Guid menuId)
    {
        await using var services = DynamoDbFixture.Current.Services();
        var writer = DynamoDbFixture.WriterFor(services, tenant);
        await writer.ExecuteAsync(writer.Update(MenusTable.Name, HeaderKey(tenant, menuId),
            new DynamoUpdate().Remove("changeSeq").Remove("publishedChangeSeq").Remove("publicationRevision")), Ct);
    }

    private static long Long(Dictionary<string, AttributeValue> item, string name) =>
        item.TryGetValue(name, out var value) ? long.Parse(value.N, CultureInfo.InvariantCulture) : 0;

    private static string Snapshot(Dictionary<string, AttributeValue> item) =>
        string.Join("|", item.OrderBy(a => a.Key, StringComparer.Ordinal)
            .Select(a => $"{a.Key}={a.Value.S}{a.Value.N}{a.Value.BOOL}{a.Value.IsBOOLSet}{a.Value.L?.Count}{a.Value.M?.Count}{a.Value.SS?.Count}"));

    /// <summary>Runs a callback at the read steps of one menu (D5-16 hook).</summary>
    internal sealed class TestReadObserver : IMenuPublishReadObserver
    {
        private Guid _menu;
        private Func<PublishReadStep, Task>? _onStep;

        public void Watch(Guid menuId, Func<PublishReadStep, Task> onStep) => (_menu, _onStep) = (menuId, onStep);

        public void Stop() => _onStep = null;

        public Task OnStepAsync(PublishReadStep readStep, CancellationToken cancellationToken) =>
            readStep.MenuId == _menu && _onStep is { } onStep ? onStep(readStep) : Task.CompletedTask;
    }
}
