using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Amazon.S3.Model;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.IntegrationTests.Worker;
using MenuX.Menus.Endpoints;
using MenuX.Menus.Infrastructure;
using MenuX.Publishing;
using MenuX.Publishing.Application;
using MenuX.Publishing.Contracts;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Endpoints;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Rollback, unpublish and the archive guard (slice 6a; D6-1…D6-6; doc 04 §4.1). Protected (doc 10 §12.2 items 1, 4
/// and 8): the whole path to the public manifest, immutable history, refusals without side effects, location scope
/// over the live and the old version's locations, idempotency and one job per menu, deleted photos, stored content
/// that is gone or damaged, crashes, lease takeover, uncertain commits, suspension and lock loss during the commit,
/// and archiving against concurrent requests. Their orderings with catalog changes are in <see cref="PublishRaceTests"/>.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class RollbackUnpublishTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>, IAsyncDisposable
{
    private const string Rollback = "rollback";
    private const string Unpublish = "unpublish";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<Guid> _tenants = [];

    private WorkerHarness Worker => host.Worker;

    /// <summary>Most tests run their job by hand, so its message stays unsent: without this, later tests would have to work it off.</summary>
    public async ValueTask DisposeAsync()
    {
        host.Reset();
        foreach (var tenant in _tenants)
        {
            await PurgeAsync(Worker, tenant);
        }
    }

    // ---- the whole path -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_rollback_restores_content_schedule_and_locations_as_a_new_version_and_keeps_history_and_draft()
    {
        var (w, menu) = await SetUpAsync();
        await DraftAsync(w, menu, "schedule", new { weekly = new[] { new { day = "mon", start = "11:00", end = "15:00" } } });
        await PublishNowAsync(w, menu);
        await RenameAsync(w, menu, "Second");
        await DraftAsync(w, menu, "schedule", null);
        await DraftAsync(w, menu, "locations", new[] { w.Airport });
        await PublishNowAsync(w, menu);
        await SettleAsync(Worker, w.Tenant);
        var pk = MenuPk(w.Tenant, menu.Id);
        var before = await ItemsAsync(w.Tenant);
        var (v1, v2) = (before[$"{pk}|VER#0000000001"], before[$"{pk}|VER#0000000002"]);
        Assert.False(before[$"{pk}|CURRENT"].ContainsKey("schedule"));
        var draft = await DraftVersionAsync(w, menu.Id);

        var job = await RequestChangeAsync(w, menu, Rollback, target: 1);
        Assert.Equal((JobTypes.Rollback, (long?)1, (long?)null), (job.Type, job.TargetPublishNumber, job.DraftVersion));
        await SettleAsync(Worker, w.Tenant);

        // One new version with version 1's values; versions 1 and 2 are byte for byte what they were.
        Assert.Equal((JobStatuses.Live, (long?)3), await StatusAsync(w, menu, job.JobId));
        var after = await ItemsAsync(w.Tenant);
        Assert.Equal(Render(v1), Render(after[$"{pk}|VER#0000000001"]));
        Assert.Equal(Render(v2), Render(after[$"{pk}|VER#0000000002"]));
        var (v3, current) = (after[$"{pk}|VER#0000000003"], after[$"{pk}|CURRENT"]);
        foreach (var name in new[] { "snapshotKey", "checksum", "schedule", "sourceDraftVersion", "sourceChangeSeq", "locationIds" })
        {
            Assert.Equal(Text(v1[name]), Text(v3[name]));
            Assert.Equal(Text(v1[name]), Text(current[name]));
        }

        Assert.Equal((v1["itemCount"].N, "1", "1"), (v3["itemCount"].N, v3["rolledBackTo"].N, current["rolledBackTo"].N));
        Assert.Equal(("LIVE", "3", "3"), (current["status"].S, current["publishNumber"].N, current["pointerRevision"].N));
        Assert.False(after.ContainsKey($"{pk}|ACTIVEJOB"));

        // Guests: on downtown again with its schedule, gone from the airport.
        var file = (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!;
        Assert.Equal((menu.Id, 3L), file.Menus.Single());
        Assert.NotNull(file.Json["menus"]![0]!["schedule"]);
        Assert.Empty((await ManifestLab.FileAsync(w.Tenant, w.Airport))!.Menus);

        // The draft wasn't touched, so it differs from what is live.
        Assert.Equal((draft, true), (await DraftVersionAsync(w, menu.Id), await FlagAsync(w, menu)));
        var versions = await w.Owner.GetJsonAsync<PublishedVersionListResponse>($"/api/menus/{menu.Id}/versions", w.Tenant);
        Assert.Equal([(3L, (long?)1), (2L, null), (1L, null)], versions.Versions.Select(v => (v.PublishNumber, v.RolledBackTo)));
        var publication = await PublicationAsync(w, menu.Id);
        Assert.Equal(((long?)3, (long?)3, (long?)1), (publication.PublishNumber, publication.PointerRevision, publication.RolledBackTo));
        Assert.Contains("menu.rollback_requested", await AuditAsync(w), StringComparison.Ordinal);

        // Publishing the draft again takes over: version 4, no trace of the rollback in CURRENT.
        Assert.Equal((JobStatuses.Committed, (long?)4), await PublishNowAsync(w, menu));
        await SettleAsync(Worker, w.Tenant);
        current = (await ItemAsync(pk, "CURRENT"))!;
        Assert.Equal((v2["checksum"].S, false, false), (current["checksum"].S, current.ContainsKey("rolledBackTo"), current.ContainsKey("schedule")));
        Assert.False(await FlagAsync(w, menu));
    }

    /// <summary>MB-6, MB-8: the design is part of the published file, the preview shows exactly that file, and a rollback brings the old look back.</summary>
    [Fact]
    public async Task A_design_is_previewed_published_changed_and_comes_back_with_a_rollback()
    {
        var (w, menu) = await SetUpAsync();
        var url = $"/api/menus/{menu.Id}/preview";
        static object Heritage(string palette, string? typography = "elegant-heritage") => new { template = "classic-heritage", options = new { palette }, typography };
        static string? Palette(JsonElement snapshot) =>
            snapshot.TryGetProperty("design", out var design) ? design.GetProperty("options").GetProperty("palette").GetString() : null;

        static string? Fonts(JsonElement snapshot) =>
            snapshot.GetProperty("design").TryGetProperty("typography", out var fonts) ? fonts.GetProperty("key").GetString() : null;

        // Trying a design saves and stores nothing.
        var draft = await DraftVersionAsync(w, menu.Id);
        var tried = await w.Owner.GetJsonAsync<MenuPreviewResponse>($"{url}?design=classic-heritage&options=palette:olive&typography=heritage", w.Tenant);
        Assert.Equal("heritage", Fonts(tried.Snapshot));
        Assert.Equal("olive", Palette(tried.Snapshot));
        Assert.Equal(tried.SnapshotKey, tried.Manifest.GetProperty("menus")[0].GetProperty("snapshotKey").GetString());
        Assert.Empty(tried.Problems);
        Assert.Null(Palette((await w.Owner.GetJsonAsync<MenuPreviewResponse>(url, w.Tenant)).Snapshot));
        foreach (var bad in new[] { "design=pink", "design=classic-heritage&options=palette:pink", "design=classic-heritage&options=palette", "design=classic-heritage&typography=trattoria" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await w.Owner.SendAsync(HttpMethod.Get, $"{url}?{bad}", w.Tenant)).StatusCode);
        }

        Assert.Equal(draft, await DraftVersionAsync(w, menu.Id));
        Assert.Empty(await ItemsAsync(w.Tenant));

        // Saved, previewed and published: guests get the content the preview showed.
        await DraftAsync(w, menu, "design", Heritage("burgundy"));
        var preview = await w.Owner.GetJsonAsync<MenuPreviewResponse>(url, w.Tenant);
        Assert.Equal((JobStatuses.Committed, (long?)1), await PublishNowAsync(w, menu));
        var first = await LiveAsync();
        Assert.Equal(("burgundy", "elegant-heritage"), (Palette(first), Fonts(first)));
        Assert.True(JsonElement.DeepEquals(preview.Snapshot, first));
        Assert.Equal(JobStatuses.Unchanged, (await PublishNowAsync(w, menu)).Status);

        // A new palette alone is a change; so are new fonts, and going back to the standard look.
        await DraftAsync(w, menu, "design", Heritage("olive"));
        Assert.True(await FlagAsync(w, menu));
        Assert.Equal((JobStatuses.Committed, (long?)2), await PublishNowAsync(w, menu));
        Assert.Equal("olive", Palette(await LiveAsync()));
        await DraftAsync(w, menu, "design", Heritage("olive", typography: null));
        Assert.Equal((JobStatuses.Committed, (long?)3), await PublishNowAsync(w, menu));
        Assert.Null(Fonts(await LiveAsync()));
        await DraftAsync(w, menu, "design", null);
        Assert.Equal((JobStatuses.Committed, (long?)4), await PublishNowAsync(w, menu));
        Assert.Null(Palette(await LiveAsync()));

        // Restoring version 1 gives its exact file again; the draft keeps its own design.
        Assert.Equal((JobStatuses.Committed, (long?)5), await ChangeNowAsync(w, menu, Rollback, target: 1));
        Assert.True(JsonElement.DeepEquals(first, await LiveAsync()));
        Assert.Null((await w.Owner.GetJsonAsync<MenuDraftResponse>($"/api/menus/{menu.Id}", w.Tenant)).Design);

        async Task<JsonElement> LiveAsync()
        {
            var key = (await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT"))!["snapshotKey"].S;
            using var file = await LocalStackFixture.Current.S3.GetObjectAsync(ManifestLab.Bucket, key, Ct);
            return await JsonSerializer.DeserializeAsync<JsonElement>(file.ResponseStream, cancellationToken: Ct);
        }
    }

    [Fact]
    public async Task An_unpublish_takes_the_menu_offline_everywhere_and_it_can_be_published_or_rolled_back_again()
    {
        var (w, menu) = await SetUpAsync(both: true);
        await PublishNowAsync(w, menu);
        await SettleAsync(Worker, w.Tenant);
        var pk = MenuPk(w.Tenant, menu.Id);
        var v1 = Render((await ItemAsync(pk, "VER#0000000001"))!);

        var job = await RequestChangeAsync(w, menu, Unpublish);
        await SettleAsync(Worker, w.Tenant);

        Assert.Equal((JobStatuses.Live, (long?)2), await StatusAsync(w, menu, job.JobId));
        var items = await ItemsAsync(w.Tenant);
        Assert.Equal((PointerStatuses.Unpublished, 0, "2"),
            (items[$"{pk}|CURRENT"]["status"].S, items[$"{pk}|CURRENT"]["locationIds"].L?.Count ?? 0, items[$"{pk}|CURRENT"]["pointerRevision"].N));
        Assert.DoesNotContain(items.Keys, k => k.Contains("|PUB#", StringComparison.Ordinal) || k.EndsWith("|ACTIVEJOB", StringComparison.Ordinal));
        Assert.Equal(v1, Render(Assert.Single(items, i => i.Key.Contains("|VER#", StringComparison.Ordinal)).Value)); // no version of its own
        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            var file = (await ManifestLab.FileAsync(w.Tenant, location))!;
            Assert.Equal("available", file.Json["status"]!.GetValue<string>());
            Assert.Empty(file.Menus);
        }

        Assert.True(await FlagAsync(w, menu));
        Assert.Equal((PointerStatuses.Unpublished, (long?)2), ((await PublicationAsync(w, menu.Id)).Status, (await PublicationAsync(w, menu.Id)).PointerRevision));
        Assert.Contains("menu.unpublish_requested", await AuditAsync(w), StringComparison.Ordinal);

        // Back online with an older version (D6-3) ...
        Assert.Equal((JobStatuses.Committed, (long?)3), await ChangeNowAsync(w, menu, Rollback, target: 1));
        Assert.Equal(PointerStatuses.Live, (await PublicationAsync(w, menu.Id)).Status);

        // ... and, offline again, by publishing the same content: that is a new version, not UNCHANGED.
        Assert.Equal((JobStatuses.Committed, (long?)4), await ChangeNowAsync(w, menu, Unpublish));
        Assert.Equal((JobStatuses.Committed, (long?)5), await PublishNowAsync(w, menu));
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal((menu.Id, 5L), (await ManifestLab.FileAsync(w.Tenant, w.Airport))!.Menus.Single());
        Assert.False(await FlagAsync(w, menu));
    }

    // ---- refusals -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Refused_requests_answer_in_order_and_have_no_side_effects()
    {
        var (w, menu) = await SetUpAsync();
        var editor = await host.Api.SignInAsync("pub-editor");
        await TestDb.AddMemberAsync(db, w.Tenant, editor.UserId, TestDb.EditorRole);
        var never = await MenuAsync(w, w.Downtown);
        await PublishNowAsync(w, menu); // 1
        await RenameAsync(w, menu, "Second");
        await PublishNowAsync(w, menu); // 2
        await ChangeNowAsync(w, menu, Rollback, target: 1); // 3 = the content of 1
        var before = await PublishRequestTests.ItemsAsync(w.Tenant);
        var audit = await AuditAsync(w);
        var key = PublishRequestTests.NewKey;

        foreach (var (label, status, code, response) in new (string, HttpStatusCode, string?, HttpResponseMessage)[]
        {
            ("permission comes first", HttpStatusCode.Forbidden, null, await SendAsync(editor, w, menu.Id, Rollback, null, null, null)),
            ("permission comes first", HttpStatusCode.Forbidden, null, await SendAsync(editor, w, menu.Id, Unpublish, null, null, null)),
            ("no key, unknown menu", HttpStatusCode.BadRequest, null, await SendAsync(w.Owner, w, Guid.CreateVersion7(), Rollback, null, 1, 3)),
            ("no version", HttpStatusCode.BadRequest, null, await SendAsync(w.Owner, w, menu.Id, Rollback, key(), null, 3)),
            ("no revision", HttpStatusCode.BadRequest, null, await SendAsync(w.Owner, w, menu.Id, Rollback, key(), 1, null)),
            ("no revision", HttpStatusCode.BadRequest, null, await SendAsync(w.Owner, w, menu.Id, Unpublish, key(), null, 0)),
            ("unknown menu", HttpStatusCode.NotFound, null, await SendAsync(w.Owner, w, Guid.CreateVersion7(), Rollback, key(), 1, 3)),
            ("unknown menu", HttpStatusCode.NotFound, null, await SendAsync(w.Owner, w, Guid.CreateVersion7(), Unpublish, key(), null, 3)),
            ("unknown version", HttpStatusCode.NotFound, "version_not_found", await SendAsync(w.Owner, w, menu.Id, Rollback, key(), 9, 3)),
            ("never published", HttpStatusCode.NotFound, "version_not_found", await SendAsync(w.Owner, w, never.Id, Rollback, key(), 1, 1)),
            ("never published", HttpStatusCode.Conflict, "menu_not_live", await SendAsync(w.Owner, w, never.Id, Unpublish, key(), null, 1)),
            ("stale page", HttpStatusCode.Conflict, "publication_changed", await SendAsync(w.Owner, w, menu.Id, Rollback, key(), 2, 2)),
            ("stale page", HttpStatusCode.Conflict, "publication_changed", await SendAsync(w.Owner, w, menu.Id, Unpublish, key(), null, 2)),
            ("the live version", HttpStatusCode.Conflict, "version_already_live", await SendAsync(w.Owner, w, menu.Id, Rollback, key(), 3, 3)),
            ("the same as the live version", HttpStatusCode.Conflict, "version_already_live", await SendAsync(w.Owner, w, menu.Id, Rollback, key(), 1, 3)),
        })
        {
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct) is { Length: > 0 } body ? body : "{}");
            var actual = problem.RootElement.TryGetProperty("code", out var value) ? value.GetString() : null;
            Assert.True(status == response.StatusCode && (code is null || code == actual), $"{label}: {(int)response.StatusCode} {actual}");
            if (code == "publication_changed")
            {
                Assert.Equal(3, problem.RootElement.GetProperty("currentPointerRevision").GetInt64());
            }
        }

        // Another tenant's owner gets 404 for this menu.
        var other = await NewWorldAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(other.Owner, other, menu.Id, Rollback, key(), 1, 3)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(other.Owner, other, menu.Id, Unpublish, key(), null, 3)).StatusCode);

        Assert.Equal(before, await PublishRequestTests.ItemsAsync(w.Tenant));
        Assert.Equal(audit, await AuditAsync(w));

        // Offline: nothing to take offline; a suspended business can do neither.
        await ChangeNowAsync(w, menu, Unpublish);
        Assert.Equal("menu_not_live", await CodeAsync(await SendAsync(w.Owner, w, menu.Id, Unpublish, key(), null, 4)));
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        before = await PublishRequestTests.ItemsAsync(w.Tenant);
        Assert.Equal("tenant_not_active", await CodeAsync(await SendAsync(w.Owner, w, menu.Id, Rollback, key(), 1, 4)));
        Assert.Equal("tenant_not_active", await CodeAsync(await SendAsync(w.Owner, w, menu.Id, Unpublish, key(), null, 4)));
        Assert.Equal(before, await PublishRequestTests.ItemsAsync(w.Tenant));
    }

    [Fact]
    public async Task Limited_members_need_every_live_location_and_every_location_of_the_old_version()
    {
        var (w, menu) = await SetUpAsync();
        await PublishNowAsync(w, menu); // 1: downtown
        await DraftAsync(w, menu, "locations", new[] { w.Downtown, w.Airport });
        await PublishNowAsync(w, menu); // 2: both
        await DraftAsync(w, menu, "locations", new[] { w.Downtown });
        await AssertForbiddenAsync(Rollback, 1); // the live version is also at the airport
        await AssertForbiddenAsync(Unpublish, null);

        await PublishNowAsync(w, menu); // 3: downtown
        await AssertForbiddenAsync(Rollback, 2); // the old version would go to the airport
        await RenameAsync(w, menu, "Third");
        await PublishNowAsync(w, menu); // 4: downtown

        // A draft elsewhere doesn't matter: neither operation publishes it.
        await DraftAsync(w, menu, "locations", new[] { w.Airport });
        Assert.Equal((JobStatuses.Committed, (long?)5), await ChangeNowAsync(w, menu, Rollback, target: 1, w.DowntownAdmin));
        Assert.Equal((JobStatuses.Committed, (long?)6), await ChangeNowAsync(w, menu, Unpublish, member: w.DowntownAdmin));
        await AssertForbiddenAsync(Rollback, 2); // also while offline
        Assert.Equal((JobStatuses.Committed, (long?)7), await ChangeNowAsync(w, menu, Rollback, target: 1, w.DowntownAdmin));

        // A version without locations is tenant-wide (D5-8): only unrestricted members.
        await DraftAsync(w, menu, "locations", Array.Empty<Guid>());
        await PublishNowAsync(w, menu); // 8: none
        await AssertForbiddenAsync(Rollback, 1);
        await AssertForbiddenAsync(Unpublish, null);
        Assert.Equal((JobStatuses.Committed, (long?)9), await ChangeNowAsync(w, menu, Unpublish, member: w.Admin));
        await AssertForbiddenAsync(Rollback, 8);

        async Task AssertForbiddenAsync(string operation, long? target)
        {
            var before = await PublishRequestTests.ItemsAsync(w.Tenant);
            var revision = (await PublicationAsync(w, menu.Id)).PointerRevision;
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(w.DowntownAdmin, w, menu.Id, operation, PublishRequestTests.NewKey(), target, revision)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, // 403 before 409
                (await SendAsync(w.DowntownAdmin, w, menu.Id, operation, PublishRequestTests.NewKey(), target, revision + 1)).StatusCode);
            Assert.Equal(before, await PublishRequestTests.ItemsAsync(w.Tenant));
        }
    }

    // ---- idempotency and one job per menu ---------------------------------------------------------------------

    [Theory]
    [InlineData(Rollback)]
    [InlineData(Unpublish)]
    public async Task Parallel_and_repeated_requests_give_one_job(string operation)
    {
        var (w, menu) = await TwoVersionsAsync();
        long? target = operation == Rollback ? 1 : null;
        var shared = PublishRequestTests.NewKey();
        string[] keys = [shared, shared, shared, PublishRequestTests.NewKey(), PublishRequestTests.NewKey(), PublishRequestTests.NewKey()];

        var responses = await Task.WhenAll(keys.Select(k => SendAsync(w.Owner, w, menu.Id, operation, k, target, 2)));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Accepted);
        var jobs = await Task.WhenAll(responses.Select(PublishRequestTests.JobAsync));
        var jobId = Assert.Single(jobs.Select(j => j.JobId).Distinct());
        Assert.Equal("publishing_in_progress", await CodeAsync(
            await PublishRequestTests.PublishAsync(w.Owner, w.Tenant, menu.Id, PublishRequestTests.NewKey(), await DraftVersionAsync(w, menu.Id))));
        Assert.Equal("publishing_in_progress", await CodeAsync(
            await SendAsync(w.Owner, w, menu.Id, operation == Rollback ? Unpublish : Rollback, PublishRequestTests.NewKey(), operation == Rollback ? null : 1, 2)));

        await RunJobAsync(Worker, w.Tenant, menu.Id, jobId);
        var before = await PublishRequestTests.ItemsAsync(w.Tenant);

        // Afterwards every key still answers with that job, and can't be used for anything else.
        foreach (var key in keys)
        {
            var replay = await SendAsync(w.Owner, w, menu.Id, operation, key, target, 2);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal((jobId, JobStatuses.Committed), ((await PublishRequestTests.JobAsync(replay)).JobId, (await PublishRequestTests.JobAsync(replay)).Status));
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendAsync(w.Owner, w, menu.Id, operation, shared, target, 3)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendAsync(w.Admin, w, menu.Id, operation, shared, target, 2)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await SendAsync(w.Owner, w, menu.Id, operation == Rollback ? Unpublish : Rollback, shared, 1, 2)).StatusCode);
        Assert.Equal(before, await PublishRequestTests.ItemsAsync(w.Tenant));
    }

    [Fact]
    public async Task Of_a_publish_a_rollback_and_an_unpublish_at_the_same_time_exactly_one_gets_the_menu()
    {
        var (w, menu) = await TwoVersionsAsync();
        await RenameAsync(w, menu, "Third");
        for (var round = 0; round < 6; round++)
        {
            var revision = (await PublicationAsync(w, menu.Id)).PointerRevision!.Value;
            var draft = await DraftVersionAsync(w, menu.Id);
            var responses = await Task.WhenAll(
                PublishRequestTests.PublishAsync(w.Owner, w.Tenant, menu.Id, PublishRequestTests.NewKey(), draft),
                SendAsync(w.Owner, w, menu.Id, Rollback, PublishRequestTests.NewKey(), 2, revision),
                SendAsync(w.Admin, w, menu.Id, Unpublish, PublishRequestTests.NewKey(), null, revision));
            var won = await PublishRequestTests.JobAsync(Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Accepted));
            Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Accepted), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
            await RunJobAsync(Worker, w.Tenant, menu.Id, won.JobId);

            // Back to a live menu on which all three are possible.
            await RenameAsync(w, menu, $"Round {round}");
            await PublishNowAsync(w, menu);
            await RenameAsync(w, menu, $"Round {round}+");
        }
    }

    [Fact]
    public async Task The_request_is_refused_when_the_publication_changes_between_its_check_and_its_write()
    {
        var (w, menu) = await TwoVersionsAsync();
        var job = new PublishJob(Guid.CreateVersion7(), menu.Id, JobTypes.Rollback, JobStatuses.Requested, null, null, ExpectedRevision: 1, null, null, 0, [],
            null, [], null, w.Owner.UserId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TargetPublishNumber: 1);
        var before = await PublishRequestTests.ItemsAsync(w.Tenant);
        var refused = await Assert.ThrowsAsync<TransactionCanceledException>(() => InStoreAsync(w.Tenant, async store =>
        {
            await store.RequestJobAsync(job, PublishRequestTests.NewKey(), "hash", 99, DateTimeOffset.UtcNow, Ct);
            return true;
        }));
        Assert.Equal("ConditionalCheckFailed", refused.CancellationReasons[4].Code);
        Assert.Equal(before, await PublishRequestTests.ItemsAsync(w.Tenant));
    }

    // ---- what a rollback needs ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // deleted while the job runs: checked right before the commit
    public async Task A_version_whose_photo_was_deleted_is_not_restored_and_the_item_is_named(bool duringTheJob)
    {
        host.Reset();
        var w = await NewWorldAsync();
        var photo = await UploadPhotoAsync(Worker, w);
        var created = await w.Owner.SendAsync(HttpMethod.Post, "/api/catalog/items", w.Tenant, CatalogBodies.Item("Pizza", imageAssetId: photo));
        var item = (await created.Content.ReadFromJsonAsync<MenuX.Catalog.Endpoints.ItemResponse>(Ct))!;
        var menu = await MenuChangeRoutes.BuildAsync(w.Owner, w.Tenant, item.Id, w.Item2, [w.Downtown]);
        await PublishNowAsync(w, menu); // 1: with the photo
        Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item.Id}", w.Tenant,
            CatalogBodies.Item("Pizza", version: item.Version))).StatusCode);
        await PublishNowAsync(w, menu); // 2: without
        Assert.Equal((JobStatuses.Committed, (long?)3), await ChangeNowAsync(w, menu, Rollback, target: 1)); // the photo exists
        Assert.Equal((JobStatuses.Committed, (long?)4), await PublishNowAsync(w, menu));

        var job = await RequestChangeAsync(w, menu, Rollback, target: 1);
        if (duringTheJob)
        {
            host.Observer.OnStep = (step, _) => step == PublishJobStep.BeforeCommit ? DeletePhotoAsync() : Task.CompletedTask;
        }
        else
        {
            await DeletePhotoAsync();
        }

        var before = await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT");
        var commits = host.Commit.Calls;
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);

        var failed = await JobAsync(w, menu.Id, job.JobId);
        var error = Assert.Single(failed.Errors);
        Assert.Equal((JobStatuses.Failed, PublishErrorCodes.ImageUnavailable, (Guid?)item.Id, "Pizza"), (failed.Status, error.Code, error.ItemId, error.ItemName!["en-US"]));
        Assert.Equal(commits, host.Commit.Calls);
        Assert.Equal(Render(before!), Render((await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT"))!));
        Assert.Null(await ItemAsync(MenuPk(w.Tenant, menu.Id), "ACTIVEJOB"));

        async Task DeletePhotoAsync() =>
            Assert.Equal(HttpStatusCode.NoContent, (await w.Owner.SendAsync(HttpMethod.Delete, $"/api/media/{photo}", w.Tenant)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_version_whose_stored_content_is_gone_or_damaged_is_not_restored(bool damaged)
    {
        var (w, menu) = await TwoVersionsAsync();
        var key = (await ItemAsync(MenuPk(w.Tenant, menu.Id), "VER#0000000001"))!["snapshotKey"].S;
        var s3 = LocalStackFixture.Current.S3;
        _ = damaged
            ? (object)await s3.PutObjectAsync(new PutObjectRequest { BucketName = ManifestLab.Bucket, Key = key, ContentBody = "{\"sections\":[]}" }, Ct)
            : await s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = ManifestLab.Bucket, Key = key }, Ct);

        var job = await RequestChangeAsync(w, menu, Rollback, target: 1);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await AssertFailedWithoutChangeAsync(w, menu, job.JobId, PublishErrorCodes.VersionUnavailable);
    }

    [Fact]
    public async Task A_rollback_that_changes_too_many_locations_for_one_transaction_fails_visibly()
    {
        var (w, menu) = await TwoVersionsAsync();
        foreach (var sk in new[] { "CURRENT", "VER#0000000001" })
        {
            await SetAsync(MenuPk(w.Tenant, menu.Id), sk, "locationIds",
                new AttributeValue { L = [.. Enumerable.Range(0, 60).Select(_ => new AttributeValue(Guid.CreateVersion7().ToString("D")))] });
        }

        var job = await RequestChangeAsync(w, menu, Rollback, target: 1);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await AssertFailedWithoutChangeAsync(w, menu, job.JobId, PublishErrorCodes.TooManyLocations);
    }

    // ---- crashes, takeover, uncertain outcomes, a moved pointer ------------------------------------------------------

    [Theory]
    [InlineData(Rollback, PublishJobStep.AfterClaim)]
    [InlineData(Rollback, PublishJobStep.BeforeCommit)]
    [InlineData(Rollback, PublishJobStep.AfterCommit)]
    [InlineData(Unpublish, PublishJobStep.AfterClaim)]
    [InlineData(Unpublish, PublishJobStep.BeforeCommit)]
    [InlineData(Unpublish, PublishJobStep.AfterCommit)]
    public async Task A_crash_at_any_step_takes_effect_once(string operation, PublishJobStep crashAt)
    {
        var (w, menu) = await TwoVersionsAsync();
        var job = await RequestChangeAsync(w, menu, operation);
        host.Observer.OnStep = (step, _) => step == crashAt ? throw new SimulatedCrashException() : Task.CompletedTask;
        await Assert.ThrowsAsync<SimulatedCrashException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
        host.Observer.OnStep = null;

        host.Clock.Advance(TimeSpan.FromMinutes(6)); // the dead worker's lease ends
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId); // and one more redelivery
        await AssertCommittedOnceAsync(w, menu, job.JobId, operation);
    }

    [Theory]
    [InlineData(Rollback)]
    [InlineData(Unpublish)]
    public async Task A_worker_whose_lease_was_taken_over_cant_commit(string operation)
    {
        var (w, menu) = await TwoVersionsAsync();
        var job = await RequestChangeAsync(w, menu, operation);
        var paused = new TaskCompletionSource();
        var resume = new TaskCompletionSource();
        host.Observer.OnStep = async (step, _) =>
        {
            if (step == PublishJobStep.BeforeCommit)
            {
                host.Observer.OnStep = null;
                paused.SetResult();
                await resume.Task;
            }
        };
        var stale = RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        host.Clock.Advance(TimeSpan.FromMinutes(6));
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        var before = await PublishRequestTests.ItemsAsync(w.Tenant);

        resume.SetResult();
        await stale;
        Assert.Equal(before, await PublishRequestTests.ItemsAsync(w.Tenant));
        await AssertCommittedOnceAsync(w, menu, job.JobId, operation);
    }

    [Theory]
    [InlineData(Rollback, true)]
    [InlineData(Rollback, false)]
    [InlineData(Unpublish, true)]
    [InlineData(Unpublish, false)]
    public async Task An_uncertain_commit_takes_effect_once(string operation, bool applied)
    {
        var (w, menu) = await TwoVersionsAsync();
        var job = await RequestChangeAsync(w, menu, operation);
        if (applied)
        {
            host.Commit.ThrowAfterApply = new TimeoutException("response lost");
            await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        }
        else
        {
            host.Commit.ThrowBeforeApply = new TimeoutException("request lost");
            await Assert.ThrowsAsync<TimeoutException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
            await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        }

        await AssertCommittedOnceAsync(w, menu, job.JobId, operation);
    }

    [Theory]
    [InlineData(Rollback, false)]
    [InlineData(Rollback, true)]
    [InlineData(Unpublish, false)]
    [InlineData(Unpublish, true)]
    public async Task A_publication_that_moved_is_never_overwritten(string operation, bool duringTheCommit)
    {
        // The lock prevents this; if it ever fails, the revision the member saw still decides (D6-1).
        var (w, menu) = await TwoVersionsAsync();
        var job = await RequestChangeAsync(w, menu, operation);
        Task MoveAsync() => SetAsync(MenuPk(w.Tenant, menu.Id), "CURRENT", "pointerRevision", N(7));
        if (duringTheCommit)
        {
            host.Commit.BeforeApply = MoveAsync;
        }
        else
        {
            await MoveAsync();
        }

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await AssertFailedWithoutChangeAsync(w, menu, job.JobId, PublishErrorCodes.PublicationChanged, revision: "7");
    }

    // ---- the tenant fence -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(Rollback)]
    [InlineData(Unpublish)]
    public async Task A_business_suspended_before_the_commit_changes_nothing(string operation)
    {
        var (w, menu) = await TwoVersionsAsync();
        var job = await RequestChangeAsync(w, menu, operation);
        var commits = host.Commit.Calls;
        host.Observer.OnStep = (step, _) => step == PublishJobStep.BeforeCommit
            ? TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended)
            : Task.CompletedTask;

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal(commits, host.Commit.Calls);
        await AssertFailedWithoutChangeAsync(w, menu, job.JobId, PublishErrorCodes.TenantNotActive);
    }

    [Fact]
    public async Task A_rollback_that_lands_after_a_lost_lock_and_a_suspension_is_taken_down()
    {
        var (w, menu) = await TwoVersionsAsync();
        await ChangeNowAsync(w, menu, Unpublish);
        await SettleAsync(Worker, w.Tenant);
        var job = await RequestChangeAsync(w, menu, Rollback, target: 1);
        host.Tenancy.FenceLosesLock = true;
        host.Commit.BeforeApply = () => TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Committed, (long?)4), await StatusAsync(menu, job.JobId, w));
        Assert.Equal(1, host.Tenancy.RecheckRequests);
        host.Tenancy.FenceLosesLock = false;
        await SettleAsync(Worker, w.Tenant);

        var file = (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!;
        Assert.Equal("unavailable", file.Json["status"]!.GetValue<string>());
        Assert.Empty(file.Menus);
    }

    // ---- archiving (D6-6) ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_live_menu_or_one_with_an_active_job_cant_be_archived()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        await AssertNotArchivedAsync("publishing_in_progress");
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await AssertNotArchivedAsync("menu_live");
        job = await RequestChangeAsync(w, menu, Unpublish);
        await AssertNotArchivedAsync("publishing_in_progress");
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);

        // Offline: archived; then neither published nor rolled back; restored: both work again.
        var key = PublishRequestTests.NewKey;
        Assert.Equal(HttpStatusCode.OK, (await ArchiveAsync(w, menu)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ArchiveAsync(w, menu)).StatusCode); // already archived
        var before = await PublishRequestTests.ItemsAsync(w.Tenant);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(w.Owner, w, menu.Id, Rollback, key(), 1, 2)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PublishRequestTests.PublishAsync(w.Owner, w.Tenant, menu.Id, key(), await DraftVersionAsync(w, menu.Id))).StatusCode);
        Assert.Equal(before, await PublishRequestTests.ItemsAsync(w.Tenant));
        Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/restore", w.Tenant,
            new { draftVersion = await DraftVersionAsync(w, menu.Id) })).StatusCode);
        Assert.Equal((JobStatuses.Committed, (long?)3), await ChangeNowAsync(w, menu, Rollback, target: 1));
        Assert.Equal((JobStatuses.Committed, (long?)4), await ChangeNowAsync(w, menu, Unpublish));
        Assert.Equal((JobStatuses.Committed, (long?)5), await PublishNowAsync(w, menu));

        async Task AssertNotArchivedAsync(string code)
        {
            var items = await PublishRequestTests.ItemsAsync(w.Tenant);
            var (version, audit) = (await DraftVersionAsync(w, menu.Id), await AuditAsync(w));
            var refused = await ArchiveAsync(w, menu);
            Assert.Equal((HttpStatusCode.Conflict, code), (refused.StatusCode, await CodeAsync(refused)));

            // The stale version still comes first: the editor's reload is what helps then.
            var stale = await w.Owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/archive", w.Tenant, new { draftVersion = version - 1 });
            Assert.Equal("version_conflict", await CodeAsync(stale));
            Assert.Equal((items, version, audit), (await PublishRequestTests.ItemsAsync(w.Tenant), await DraftVersionAsync(w, menu.Id), await AuditAsync(w)));
            Assert.Equal("draft", (await w.Owner.GetJsonAsync<MenuDraftResponse>($"/api/menus/{menu.Id}", w.Tenant)).Status);
        }
    }

    [Fact]
    public async Task Once_an_archive_was_allowed_no_publish_or_rollback_of_that_draft_starts()
    {
        // The archive stands still between Publishing's answer and its own write to the Menus table.
        var (w, menu) = await TwoVersionsAsync();
        await ChangeNowAsync(w, menu, Unpublish);
        var version = await DraftVersionAsync(w, menu.Id);
        Assert.Equal(MenuArchiveDecision.Allowed, await CloseAsync(w, menu, version));
        var before = await PublishRequestTests.ItemsAsync(w.Tenant);

        var publish = await PublishRequestTests.PublishAsync(w.Owner, w.Tenant, menu.Id, PublishRequestTests.NewKey(), version);
        var rollback = await SendAsync(w.Owner, w, menu.Id, Rollback, PublishRequestTests.NewKey(), 1, 3);
        Assert.Equal((HttpStatusCode.Conflict, "menu_being_archived"), (publish.StatusCode, await CodeAsync(publish)));
        Assert.Equal((HttpStatusCode.Conflict, "menu_being_archived"), (rollback.StatusCode, await CodeAsync(rollback)));
        Assert.Equal(before, await PublishRequestTests.ItemsAsync(w.Tenant));

        // A slower archive of an older draft can't reopen it; a newer draft is open.
        Assert.Equal(MenuArchiveDecision.Allowed, await CloseAsync(w, menu, version - 1));
        Assert.Equal("menu_being_archived", await CodeAsync(
            await PublishRequestTests.PublishAsync(w.Owner, w.Tenant, menu.Id, PublishRequestTests.NewKey(), version)));
        await RenameAsync(w, menu, "Edited");
        Assert.Equal((JobStatuses.Committed, (long?)4), await PublishNowAsync(w, menu));
    }

    [Theory]
    [InlineData(Rollback)]
    [InlineData("publish")]
    public async Task An_archive_and_a_request_at_the_same_time_never_both_succeed(string operation)
    {
        var (w, _) = await SetUpAsync();
        var outcomes = new List<bool>();
        for (var round = 0; round < 10; round++)
        {
            var menu = await MenuAsync(w, w.Downtown);
            await PublishNowAsync(w, menu);
            await ChangeNowAsync(w, menu, Unpublish);
            var version = await DraftVersionAsync(w, menu.Id);
            var request = operation == Rollback
                ? SendAsync(w.Owner, w, menu.Id, Rollback, PublishRequestTests.NewKey(), 1, 2)
                : PublishRequestTests.PublishAsync(w.Owner, w.Tenant, menu.Id, PublishRequestTests.NewKey(), version);
            var archive = ArchiveAsync(w, menu);
            await Task.WhenAll(request, archive);

            var (requested, archived) = ((await request).StatusCode == HttpStatusCode.Accepted, (await archive).StatusCode == HttpStatusCode.OK);
            Assert.True(requested != archived, $"round {round}: request {(await request).StatusCode}, archive {(await archive).StatusCode}");
            var status = (await w.Owner.GetJsonAsync<MenuDraftResponse>($"/api/menus/{menu.Id}", w.Tenant)).Status;
            Assert.Equal((archived, requested), (status == "archived", await ItemAsync(MenuPk(w.Tenant, menu.Id), "ACTIVEJOB") is not null));
            outcomes.Add(archived);
        }

        Assert.Equal(10, outcomes.Count);
    }

    [Fact]
    public async Task A_menu_that_was_archived_while_live_can_still_be_taken_offline()
    {
        var (w, menu) = await SetUpAsync();
        await PublishNowAsync(w, menu);
        await DynamoDbFixture.Current.Client.UpdateItemAsync(new UpdateItemRequest // as it was possible before D6-6
        {
            TableName = DynamoDbFixture.Table(MenusTable.Name),
            Key = new() { ["PK"] = new($"T#{w.Tenant:D}"), ["SK"] = new($"MENU#{menu.Id:D}") },
            UpdateExpression = "SET #s = :a",
            ExpressionAttributeNames = new() { ["#s"] = "status" },
            ExpressionAttributeValues = new() { [":a"] = new("archived") },
        }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(w.Owner, w, menu.Id, Rollback, PublishRequestTests.NewKey(), 1, 1)).StatusCode);
        Assert.Equal((JobStatuses.Committed, (long?)2), await ChangeNowAsync(w, menu, Unpublish));
        await SettleAsync(Worker, w.Tenant);
        Assert.Empty((await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Menus);
    }

    [Fact]
    public async Task The_tenant_purge_removes_the_new_items_too()
    {
        var (w, menu) = await TwoVersionsAsync();
        await ChangeNowAsync(w, menu, Rollback, target: 1);
        await ChangeNowAsync(w, menu, Unpublish);
        Assert.Equal(HttpStatusCode.OK, (await ArchiveAsync(w, menu)).StatusCode);
        Assert.NotNull(await ItemAsync(MenuPk(w.Tenant, menu.Id), "ARCHIVEGUARD"));

        var purge = Worker.Services.GetServices<ITenantDataPurge>().Single(p => p.ModuleKey == PublishingModule.PurgeModuleKey);
        for (var pass = 0; pass < 20 && await purge.PurgeAsync(w.Tenant, Ct) > 0; pass++)
        {
        }

        Assert.Null(await ItemAsync(MenuPk(w.Tenant, menu.Id), "ARCHIVEGUARD")); // read by key: also finds items without tenant tags
        Assert.Empty(await PublishRequestTests.RawItemsAsync(w.Tenant));
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private async Task<PublishWorld> NewWorldAsync()
    {
        var w = await WorldAsync(db, host.Api);
        _tenants.Add(w.Tenant);
        return w;
    }

    private async Task<(PublishWorld W, RouteMenu Menu)> SetUpAsync(bool both = false)
    {
        host.Reset();
        var w = await NewWorldAsync();
        return (w, await MenuAsync(w, both ? [w.Downtown, w.Airport] : [w.Downtown]));
    }

    /// <summary>Version 1 "Lunch" and version 2 "Second" (live), both at downtown.</summary>
    private async Task<(PublishWorld W, RouteMenu Menu)> TwoVersionsAsync()
    {
        var (w, menu) = await SetUpAsync();
        await PublishNowAsync(w, menu);
        await RenameAsync(w, menu, "Second");
        await PublishNowAsync(w, menu);
        return (w, menu);
    }

    private async Task<(string Status, long? PublishNumber)> PublishNowAsync(PublishWorld w, RouteMenu menu)
    {
        var job = await RequestAsync(w, menu.Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        return await StatusAsync(w, menu, job.JobId);
    }

    private async Task<(string Status, long? PublishNumber)> ChangeNowAsync(PublishWorld w, RouteMenu menu, string operation, long? target = null, ApiClient? member = null)
    {
        var job = await RequestChangeAsync(w, menu, operation, target, member);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        return await StatusAsync(w, menu, job.JobId);
    }

    /// <summary>Requests a rollback (default: to version 1) or unpublish of what is live now.</summary>
    private static Task<PublishJobResponse> RequestChangeAsync(PublishWorld w, RouteMenu menu, string operation, long? target = null, ApiClient? member = null) =>
        operation == Rollback ? RequestRollbackAsync(w, menu.Id, target ?? 1, member) : RequestUnpublishAsync(w, menu.Id, member);

    private static async Task<(string Status, long? PublishNumber)> StatusAsync(PublishWorld w, RouteMenu menu, Guid jobId)
    {
        var job = await JobAsync(w, menu.Id, jobId);
        return (job.Status, job.PublishNumber);
    }

    /// <summary>Read from the table: the API refuses members of a suspended business.</summary>
    private static async Task<(string Status, long? PublishNumber)> StatusAsync(RouteMenu menu, Guid jobId, PublishWorld w)
    {
        var job = (await ItemAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{jobId:D}"))!;
        return (job["status"].S, job.TryGetValue("publishNumber", out var n) ? long.Parse(n.N, System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    private static async Task AssertCommittedOnceAsync(PublishWorld w, RouteMenu menu, Guid jobId, string operation)
    {
        Assert.Equal((JobStatuses.Committed, (long?)3), await StatusAsync(menu, jobId, w));
        var items = await ItemsAsync(w.Tenant);
        var pk = MenuPk(w.Tenant, menu.Id);
        Assert.Equal((operation == Rollback ? PointerStatuses.Live : PointerStatuses.Unpublished, "3"),
            (items[$"{pk}|CURRENT"]["status"].S, items[$"{pk}|CURRENT"]["pointerRevision"].N));
        Assert.Equal(operation == Rollback ? 3 : 2, items.Keys.Count(k => k.Contains("|VER#", StringComparison.Ordinal)));
        Assert.False(items.ContainsKey($"{pk}|ACTIVEJOB"));
        var published = Assert.Single(items.Values, i => i["SK"].S.StartsWith("EVT#", StringComparison.Ordinal)
            && i["type"].S == PublishingEvents.MenuPublicationCommitted && i["payload"].S.Contains(jobId.ToString("D"), StringComparison.Ordinal));
        var body = JsonSerializer.Deserialize<MenuPublicationCommittedEvent>(published["payload"].S, JsonSerializerOptions.Web)!;
        Assert.Equal((operation == Rollback ? JobTypes.Rollback : JobTypes.Unpublish, 3L, (long?)null), (body.PublicationType, body.PointerRevision, body.SourceChangeSeq));
    }

    private static async Task AssertFailedWithoutChangeAsync(PublishWorld w, RouteMenu menu, Guid jobId, string code, string revision = "2")
    {
        var items = await ItemsAsync(w.Tenant);
        var pk = MenuPk(w.Tenant, menu.Id);
        var job = items[$"{pk}|JOB#{jobId:D}"];
        Assert.Equal((JobStatuses.Failed, code), (job["status"].S, Assert.Single(JsonSerializer.Deserialize<List<PublishError>>(job["errors"].S, JsonSerializerOptions.Web)!).Code));
        Assert.Equal((PointerStatuses.Live, "2", revision),
            (items[$"{pk}|CURRENT"]["status"].S, items[$"{pk}|CURRENT"]["publishNumber"].N, items[$"{pk}|CURRENT"]["pointerRevision"].N));
        Assert.Equal(2, items.Keys.Count(k => k.Contains("|VER#", StringComparison.Ordinal)));
        Assert.False(items.ContainsKey($"{pk}|ACTIVEJOB"));
    }

    private static Task RenameAsync(PublishWorld w, RouteMenu menu, string name) => PutAsync(w, $"/api/menus/{menu.Id}",
        async () => new { name = MenuChangeRoutes.Text(name), draftVersion = await DraftVersionAsync(w, menu.Id) });

    private static Task DraftAsync(PublishWorld w, RouteMenu menu, string part, object? value) => PutAsync(w, $"/api/menus/{menu.Id}/{part}",
        async () => new Dictionary<string, object?> { [part == "locations" ? "locationIds" : part] = value, ["draftVersion"] = await DraftVersionAsync(w, menu.Id) });

    private static async Task PutAsync(PublishWorld w, string url, Func<Task<object>> body) =>
        Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Put, url, w.Tenant, await body())).StatusCode);

    private static async Task<HttpResponseMessage> ArchiveAsync(PublishWorld w, RouteMenu menu) =>
        await w.Owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/archive", w.Tenant, new { draftVersion = await DraftVersionAsync(w, menu.Id) });

    private Task<MenuArchiveDecision> CloseAsync(PublishWorld w, RouteMenu menu, long version) =>
        InStoreAsync(w.Tenant, store => store.TryCloseForArchiveAsync(menu.Id, version, Ct));

    private async Task<T> InStoreAsync<T>(Guid tenant, Func<PublishingStore, Task<T>> action)
    {
        await using var scope = Worker.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
        return await action(scope.ServiceProvider.GetRequiredService<PublishingStore>());
    }

    private static async Task<bool> FlagAsync(PublishWorld w, RouteMenu menu) =>
        (await w.Owner.GetJsonAsync<MenuDraftResponse>($"/api/menus/{menu.Id}", w.Tenant)).HasUnpublishedChanges;

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return problem.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static async Task<string> AuditAsync(PublishWorld w) =>
        string.Join('\n', (await w.Owner.GetJsonAsync<List<MenuX.Audit.Endpoints.AuditEndpoints.AuditEventResponse>>("/api/audit?limit=200", w.Tenant))
            .Select(e => $"{e.Id} {e.Action}"));

    private static string Render(Dictionary<string, AttributeValue> item) =>
        string.Join(';', item.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={Text(a.Value)}"));

    private static string Text(AttributeValue value) =>
        value.S ?? value.N ?? value.BOOL?.ToString() ?? (value.L is { } list ? string.Join(',', list.Select(Text)) : "?");
}
