using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Catalog.Endpoints;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Media.Contracts;
using MenuX.Media.Infrastructure;
using MenuX.Publishing.Application;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Endpoints;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using MenuX.Tenancy.Endpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// The guest files of slice 7a (doc 13 §1j): names, tax setting and price note in the manifest (D7-9, D7-14), menu prices
/// on items with sizes (D7-8) and the public copies of published photos (D7-10). Protected (doc 10 §12.2 items 1, 3, 4
/// and 5): no photo is public before its menu is committed, a failure at any step exposes and loses nothing, removal
/// against publishing and restoring, tenant isolation, repair and the purge.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class GuestFilesTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>, IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<Guid> _tenants = [];

    private WorkerHarness Worker => host.Worker;

    private static IAmazonS3 S3 => LocalStackFixture.Current.S3;

    public async ValueTask DisposeAsync()
    {
        host.Reset();
        foreach (var tenant in _tenants)
        {
            await PurgeAsync(Worker, tenant);
        }
    }

    // ---------------------------------------------------------------- names, tax setting, price note

    [Fact]
    public async Task Names_tax_setting_and_price_note_reach_guests_and_follow_every_change()
    {
        var w = await NewWorldAsync();
        var menu = await MenuAsync(w, w.Downtown);
        await PublishAndSettleAsync(w, menu);

        var file = (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json;
        Assert.Equal("Lunch", file["menus"]![0]!["name"]!["en-US"]!.GetValue<string>());
        Assert.False(file.ContainsKey("taxInclusive")); // nothing assumed (D7-9)
        Assert.False(file.ContainsKey("priceNote"));
        Assert.Null((await LocationAsync(w, w.Downtown)).PriceDisplay.TaxInclusive);

        AssertStatus(HttpStatusCode.OK, await UpdateLocationAsync(w, new { priceDisplay = new { taxInclusive = false, priceNote = new Dictionary<string, string> { ["en-US"] = " Tax is added at checkout. " } } }));
        AssertStatus(HttpStatusCode.OK, await UpdateLocationAsync(w, new { name = "Main Street" })); // leaves the setting alone
        AssertStatus(HttpStatusCode.OK, await w.Owner.SendAsync(HttpMethod.Put, "/api/tenant", w.Tenant, new { displayName = "Palm Court" }));
        await SettleAsync(Worker, w.Tenant);
        file = (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json;
        Assert.Equal(("Palm Court", "Main Street", false, "Tax is added at checkout."),
            (file["businessName"]!.GetValue<string>(), file["locationName"]!.GetValue<string>(), file["taxInclusive"]!.GetValue<bool>(), file["priceNote"]!["en-US"]!.GetValue<string>()));

        // The draft's new name reaches guests with the next publish only.
        await RenameAsync(w, menu, "Brunch");
        await UpdateLocationAsync(w, new { priceDisplay = new { taxInclusive = (bool?)null } }); // back to "not chosen"
        await SettleAsync(Worker, w.Tenant);
        file = (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json;
        Assert.Equal("Lunch", file["menus"]![0]!["name"]!["en-US"]!.GetValue<string>());
        Assert.False(file.ContainsKey("taxInclusive"));
        Assert.False(file.ContainsKey("priceNote")); // the object replaces the whole setting
        await PublishAndSettleAsync(w, menu);
        Assert.Equal("Brunch", (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json["menus"]![0]!["name"]!["en-US"]!.GetValue<string>());

        // A restore brings the old version's name back.
        await RequestRollbackAsync(w, menu.Id, 1);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal("Lunch", (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json["menus"]![0]!["name"]!["en-US"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_invalid_price_note_is_refused_without_side_effects()
    {
        var w = await NewWorldAsync();
        foreach (var note in new[] { new Dictionary<string, string> { ["fr-FR"] = "TVA" }, new Dictionary<string, string> { ["en-US"] = new('x', 301) } })
        {
            var refused = await UpdateLocationAsync(w, new { name = "Changed", priceDisplay = new { taxInclusive = true, priceNote = note } });
            AssertStatus(HttpStatusCode.BadRequest, refused);
            Assert.Contains("priceDisplay.priceNote", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        var location = await LocationAsync(w, w.Downtown);
        Assert.NotEqual("Changed", location.Name);
        Assert.Null(location.PriceDisplay.TaxInclusive);
    }

    [Fact]
    public async Task A_menu_published_before_names_were_stored_gets_its_name_from_the_snapshot_and_is_rebuilt_once()
    {
        var w = await NewWorldAsync();
        var menu = await MenuAsync(w, w.Downtown);
        await PublishAndSettleAsync(w, menu);
        await RemoveAttributeAsync(MenuPk(w.Tenant, menu.Id), "CURRENT", "menuName");
        await SetAsync(LocationPk(w.Tenant, w.Downtown), "MANIFEST", "builtInputs", new("a hash of the old format"));

        Assert.Equal(1, (await SweepAsync(w)).ChangedInputs);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal("Lunch", (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json["menus"]![0]!["name"]!["en-US"]!.GetValue<string>());
        Assert.Equal(0, (await SweepAsync(w)).Total);
    }

    // ---------------------------------------------------------------- menu prices on items with sizes (D7-8)

    [Fact]
    public async Task A_price_conflict_is_never_created_blocks_publishing_while_visible_and_keeps_the_live_menu()
    {
        var w = await NewWorldAsync();
        var menu = await MenuAsync(w, w.Downtown);
        var url = $"/api/menus/{menu.Id}/sections/{menu.Section1}/items/{w.Item1}";
        AssertStatus(HttpStatusCode.OK, await PutDraftAsync(w, menu, url, new() { ["priceOverride"] = new { amount = 700 } })); // no sizes yet
        await PublishAndSettleAsync(w, menu);
        var live = await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT");

        // Sizes added later: the conflict exists, and a publish that would show it is refused.
        await AddSizesAsync(w, w.Item1);
        var failed = await RunPublishAsync(w, menu);
        Assert.Equal(JobStatuses.Failed, failed.Status);
        Assert.Equal((PublishErrorCodes.PriceConflict, (Guid?)w.Item1), (Assert.Single(failed.Errors).Code, failed.Errors[0].ItemId));
        Assert.Equal(live!["checksum"].S, (await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT"))!["checksum"].S);

        // Hidden with its old price: publishing works. Visible again: refused again.
        AssertStatus(HttpStatusCode.OK, await PutDraftAsync(w, menu, url, new() { ["priceOverride"] = new { amount = 700 }, ["hidden"] = true }));
        Assert.Equal(JobStatuses.Committed, (await RunPublishAsync(w, menu)).Status);
        AssertStatus(HttpStatusCode.OK, await PutDraftAsync(w, menu, url, new() { ["priceOverride"] = new { amount = 700 }, ["hidden"] = false }));
        Assert.Equal(PublishErrorCodes.PriceConflict, Assert.Single((await RunPublishAsync(w, menu)).Errors).Code);

        // A new or different menu price on an item with sizes is refused; removing it resolves the conflict.
        var version = await DraftVersionAsync(w, menu.Id);
        await AddSizesAsync(w, w.Item2);
        AssertStatus(HttpStatusCode.BadRequest, await PutDraftAsync(w, menu, url, new() { ["priceOverride"] = new { amount = 800 } }));
        AssertStatus(HttpStatusCode.BadRequest, await w.Owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{menu.Section1}/items", w.Tenant,
            new { itemId = w.Item2, priceOverride = new { amount = 800 }, draftVersion = version }));
        Assert.Equal(version, await DraftVersionAsync(w, menu.Id)); // nothing changed
        AssertStatus(HttpStatusCode.OK, await PutDraftAsync(w, menu, url, new() { ["priceOverride"] = null }));
        Assert.Equal(JobStatuses.Committed, (await RunPublishAsync(w, menu)).Status);
    }

    [Fact]
    public async Task An_old_version_with_a_price_conflict_says_so_and_can_be_restored()
    {
        var w = await NewWorldAsync();
        var menu = await MenuAsync(w, w.Downtown);
        await AddSizesAsync(w, w.Item1);
        await PublishAndSettleAsync(w, menu);
        await RenameAsync(w, menu, "Second");
        await PublishAndSettleAsync(w, menu);
        Assert.All((await VersionsAsync(w, menu)).Versions, v => Assert.False(v.HasPriceConflict));

        // Version 1 as it could be published before D7-8: other content, and no stored mark.
        var pk = MenuPk(w.Tenant, menu.Id);
        const string first = "VER#0000000001";
        var old = GuestFileExamplesTests.WithPriceConflict((await BytesAsync((await ItemAsync(pk, first))!["snapshotKey"].S))!);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(old));
        using (var body = new MemoryStream(old))
        {
            await S3.PutObjectAsync(new PutObjectRequest { BucketName = ManifestLab.Bucket, Key = SnapshotStorage.Key(w.Tenant, hash), InputStream = body }, Ct);
        }

        await SetAsync(pk, first, "snapshotKey", new(SnapshotStorage.Key(w.Tenant, hash)));
        await SetAsync(pk, first, "checksum", new(hash));
        await RemoveAttributeAsync(pk, first, "priceConflict");
        Assert.Equal([(2L, false), (1L, true)], (await VersionsAsync(w, menu)).Versions.Select(v => (v.PublishNumber, v.HasPriceConflict)));

        await RequestRollbackAsync(w, menu.Id, 1);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal([(3L, true), (2L, false), (1L, true)], (await VersionsAsync(w, menu)).Versions.Select(v => (v.PublishNumber, v.HasPriceConflict)));
        Assert.Equal(hash, (await ItemAsync(pk, "CURRENT"))!["checksum"].S); // the old content, unchanged
    }

    // ---------------------------------------------------------------- photo copies (D7-10)

    [Fact]
    public async Task A_photo_is_public_only_after_its_menu_was_committed_and_before_the_manifest_points_to_it()
    {
        var w = await NewWorldAsync();
        var (menu, photo, _) = await MenuWithPhotoAsync(w);
        var other = await UploadPhotoAsync(Worker, w); // never on a menu

        // A publish that fails after building its snapshot exposes nothing.
        host.Observer.OnStep = (step, _) => step == PublishJobStep.BeforeCommit
            ? TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended) : Task.CompletedTask;
        var refused = await RequestAsync(w, menu.Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, refused.JobId);
        host.Observer.OnStep = null;
        Assert.Equal("FAILED", (await ItemAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{refused.JobId:D}"))!["status"].S);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);
        await SettleAsync(Worker, w.Tenant);
        Assert.Empty(await CopiesAsync(w.Tenant));

        // Committed: the copies exist when the builder is about to write the manifest, which doesn't list the menu yet.
        var job = await RequestAsync(w, menu.Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Empty(await CopiesAsync(w.Tenant));
        var lab = new ManifestLab(Worker, db);
        var clock = new ManualClock();
        await lab.MarkAsync(w.Tenant, w.Downtown, clock);
        var builder = lab.Builder(w.Tenant, w.Downtown, clock);
        await builder.ToAsync(ManifestBuildStep.BeforePut);
        Assert.Equal(await RenditionsAsync(w, photo), await CopiesAsync(w.Tenant)); // both sizes, only this photo
        Assert.DoesNotContain(await CopiesAsync(w.Tenant), k => k.Contains(other.ToString("D"), StringComparison.Ordinal));
        Assert.Empty((await ManifestLab.FileAsync(w.Tenant, w.Downtown))?.Menus ?? []);
        Assert.Null(await builder.FinishAsync());
        Assert.Single((await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Menus);

        using var copy = await S3.GetObjectAsync(ManifestLab.Bucket, (await CopiesAsync(w.Tenant))[0], Ct);
        Assert.Equal((PhotoStorage.ContentType, PhotoStorage.CacheControl), (copy.Headers.ContentType, copy.Headers.CacheControl));
        await SettleAsync(Worker, w.Tenant);
    }

    [Fact]
    public async Task A_failed_copy_leaves_the_old_manifest_and_the_retry_completes_it()
    {
        var w = await NewWorldAsync();
        var (menu, photo, _) = await MenuWithPhotoAsync(w);
        var job = await RequestAsync(w, menu.Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await new ManifestLab(Worker, db).MarkAsync(w.Tenant, w.Downtown, host.Clock);

        var faults = new PutFaults { Refuse = (new AmazonS3Exception("down") { StatusCode = HttpStatusCode.ServiceUnavailable }, 1) };
        await Assert.ThrowsAsync<AmazonS3Exception>(() => BuildAsync(w, faults));
        Assert.Null(await ManifestLab.FileAsync(w.Tenant, w.Downtown));
        Assert.True((await new ManifestLab(Worker, db).StateAsync(w.Tenant, w.Downtown))!.Dirty);

        await BuildAsync(w, faults); // the redelivered message
        Assert.Equal(await RenditionsAsync(w, photo), await CopiesAsync(w.Tenant));
        Assert.Single((await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Menus);
        await SettleAsync(Worker, w.Tenant);
    }

    [Fact]
    public async Task A_copy_stays_while_a_version_can_be_restored_and_goes_when_the_photo_is_deleted_and_no_live_menu_uses_it()
    {
        var w = await NewWorldAsync();
        var (menu, photo, item) = await MenuWithPhotoAsync(w);
        await PublishAndSettleAsync(w, menu); // 1: with the photo
        var copies = await CopiesAsync(w.Tenant);
        Assert.Equal(2, copies.Count);

        await SetItemAsync(w, item, photo: null);
        await PublishAndSettleAsync(w, menu); // 2: without
        Assert.Equal(0, (await SweepAsync(w)).PhotoCopies);
        Assert.Equal(copies, await CopiesAsync(w.Tenant)); // version 1 can still be restored
        await RequestRollbackAsync(w, menu.Id, 1);
        await SettleAsync(Worker, w.Tenant); // 3: the photo is live again

        // Deleted while live: guests keep seeing it, also when the menu is offline for a moment it can't come back.
        AssertStatus(HttpStatusCode.NoContent, await w.Owner.SendAsync(HttpMethod.Delete, $"/api/media/{photo}", w.Tenant));
        Assert.Equal(0, (await SweepAsync(w)).PhotoCopies);
        Assert.Equal(copies, await CopiesAsync(w.Tenant));

        // A job in progress may have checked the photo before it was deleted: no removal until it ended.
        var job = await RequestUnpublishAsync(w, menu.Id);
        var waiting = await RequestAsync(w, (await OtherMenuAsync(w)).Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal(0, (await SweepAsync(w)).PhotoCopies);
        Assert.Equal(copies, await CopiesAsync(w.Tenant));
        await RunJobAsync(Worker, w.Tenant, waiting.MenuId, waiting.JobId);
        Assert.Equal(1, (await SweepAsync(w)).PhotoCopies);
        Assert.Empty(await CopiesAsync(w.Tenant));
        Assert.DoesNotContain(await ManifestLab.ObjectVersionsAsync(w.Tenant), k => k.Contains("/photos/", StringComparison.Ordinal)); // no old version either
        await SettleAsync(Worker, w.Tenant);
    }

    [Fact]
    public async Task Removing_a_copy_never_touches_the_private_files_and_a_suspension_keeps_the_copies()
    {
        var w = await NewWorldAsync();
        var (menu, photo, item) = await MenuWithPhotoAsync(w);
        await PublishAndSettleAsync(w, menu);
        await SetItemAsync(w, item, photo: null);
        await PublishAndSettleAsync(w, menu);
        await SweepAsync(w);
        Assert.Equal(3, await PrivateFilesAsync(w, photo)); // the original and both sizes

        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        await SettleAsync(Worker, w.Tenant);
        await SweepAsync(w);
        Assert.Equal(2, (await CopiesAsync(w.Tenant)).Count); // D7-11, as D5-14
        Assert.Equal(ManifestDocument.Unavailable, (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Status);
    }

    [Fact]
    public async Task The_reconciler_and_the_rebuild_command_restore_lost_copies()
    {
        var w = await NewWorldAsync();
        var (menu, photo, _) = await MenuWithPhotoAsync(w);
        await PublishAndSettleAsync(w, menu);
        var copies = await CopiesAsync(w.Tenant);

        await S3.DeleteObjectAsync(ManifestLab.Bucket, copies[0], Ct);
        Assert.Equal(1, (await SweepAsync(w)).PhotoCopies);
        Assert.Equal(copies, await CopiesAsync(w.Tenant));
        Assert.Equal(0, (await SweepAsync(w)).PhotoCopies);

        await S3.DeleteObjectAsync(ManifestLab.Bucket, copies[1], Ct);
        await Worker.Services.GetRequiredService<PublicFilesRebuild>().RunAsync(w.Tenant, Ct);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(copies, await CopiesAsync(w.Tenant));

        // Copy and source both gone: reported, and the menu stays visible.
        AssertStatus(HttpStatusCode.NoContent, await w.Owner.SendAsync(HttpMethod.Delete, $"/api/media/{photo}", w.Tenant));
        await S3.DeleteObjectAsync(ManifestLab.Bucket, copies[0], Ct);
        Assert.Equal(0, (await SweepAsync(w)).PhotoCopies);
        await Worker.Services.GetRequiredService<PublicFilesRebuild>().RunAsync(w.Tenant, Ct);
        await SettleAsync(Worker, w.Tenant);
        Assert.Single((await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Menus);
    }

    [Fact]
    public async Task A_missing_live_snapshot_keeps_every_copy()
    {
        var w = await NewWorldAsync();
        var (menu, photo, _) = await MenuWithPhotoAsync(w);
        await PublishAndSettleAsync(w, menu);
        AssertStatus(HttpStatusCode.NoContent, await w.Owner.SendAsync(HttpMethod.Delete, $"/api/media/{photo}", w.Tenant));
        await S3.DeleteObjectAsync(ManifestLab.Bucket, (await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT"))!["snapshotKey"].S, Ct);

        Assert.Equal(0, (await SweepAsync(w)).PhotoCopies); // what the live menu uses is unknown
        Assert.Equal(2, (await CopiesAsync(w.Tenant)).Count);
    }

    [Fact]
    public async Task Another_business_can_neither_read_nor_copy_a_photo()
    {
        var w = await NewWorldAsync();
        var other = await NewWorldAsync();
        var photo = await UploadPhotoAsync(Worker, w);
        var key = MediaStore.RenditionKey(w.Tenant, photo, 400);
        Assert.NotNull(await InTenantAsync(w.Tenant, sp => sp.GetRequiredService<IMediaApi>().ReadRenditionAsync(photo, key, Ct)));
        Assert.Null(await InTenantAsync(w.Tenant, sp => sp.GetRequiredService<IMediaApi>().ReadRenditionAsync(photo, MediaStore.SourceKey(w.Tenant, photo), Ct))); // the original
        Assert.Null(await InTenantAsync(other.Tenant, sp => sp.GetRequiredService<IMediaApi>().ReadRenditionAsync(photo, key, Ct)));

        var foreign = new SnapshotPhoto(Guid.NewGuid(), new Dictionary<string, string>(), photo, [key]);
        Assert.Equal(0, await InTenantAsync(other.Tenant, sp => sp.GetRequiredService<PhotoCopies>().EnsureAsync([foreign], null, Ct)));
        Assert.Empty(await CopiesAsync(other.Tenant));
        Assert.Empty(await CopiesAsync(w.Tenant));
    }

    [Fact]
    public async Task Copies_that_land_after_the_purge_are_removed_again()
    {
        var w = await NewWorldAsync();
        var (menu, photo, _) = await MenuWithPhotoAsync(w);
        await PublishAndSettleAsync(w, menu);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Deleting);
        await PurgeAsync(Worker, w.Tenant);
        Assert.Empty(await ManifestLab.ObjectVersionsAsync(w.Tenant));

        var late = new SnapshotPhoto(Guid.NewGuid(), new Dictionary<string, string>(), photo, [MediaStore.RenditionKey(w.Tenant, photo, 400)]);
        Assert.Equal(0, await InTenantAsync(w.Tenant, sp => sp.GetRequiredService<PhotoCopies>().EnsureAsync([late], null, Ct)));
        Assert.Empty(await ManifestLab.ObjectVersionsAsync(w.Tenant));

        // A builder that crashed after such a copy: its redelivered message cleans up.
        await S3.PutObjectAsync(new PutObjectRequest { BucketName = ManifestLab.Bucket, Key = PhotoStorage.Key(w.Tenant, photo, "400.webp"), ContentBody = "late" }, Ct);
        await BuildAsync(w, new PutFaults());
        Assert.Empty(await ManifestLab.ObjectVersionsAsync(w.Tenant));
    }

    // ---------------------------------------------------------------- helpers

    private async Task<PublishWorld> NewWorldAsync()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        _tenants.Add(w.Tenant);
        return w;
    }

    private async Task<(RouteMenu Menu, Guid Photo, Guid Item)> MenuWithPhotoAsync(PublishWorld w)
    {
        var photo = await UploadPhotoAsync(Worker, w);
        var created = await w.Owner.SendAsync(HttpMethod.Post, "/api/catalog/items", w.Tenant, CatalogBodies.Item("Pizza", imageAssetId: photo));
        var item = (await created.Content.ReadFromJsonAsync<ItemResponse>(Ct))!.Id;
        return (await MenuChangeRoutes.BuildAsync(w.Owner, w.Tenant, item, w.Item2, [w.Downtown]), photo, item);
    }

    private static Task<RouteMenu> OtherMenuAsync(PublishWorld w) => MenuAsync(w, w.Airport);

    private async Task PublishAndSettleAsync(PublishWorld w, RouteMenu menu)
    {
        var job = await RequestAsync(w, menu.Id);
        await SettleAsync(Worker, w.Tenant);
        var ended = await JobAsync(w, menu.Id, job.JobId);
        Assert.True(ended.Status == JobStatuses.Live, $"{ended.Status} {string.Join(',', ended.Errors.Select(e => e.Code))}");
    }

    private async Task<PublishJobResponse> RunPublishAsync(PublishWorld w, RouteMenu menu)
    {
        var job = await RequestAsync(w, menu.Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        return await JobAsync(w, menu.Id, job.JobId);
    }

    /// <summary>Handles one manifest message with <paramref name="faults"/> on the photo writes only.</summary>
    private Task<bool> BuildAsync(PublishWorld w, PutFaults faults) => InTenantAsync(w.Tenant, async sp =>
    {
        var registration = Worker.Services.GetRequiredService<MessageHandlerRegistry>().For(QueueNames.Publishing, PublishingStore.MessageManifestDirty).Single();
        var storage = new PhotoStorage(S3PutProxy.Wrap(sp.GetRequiredService<IAmazonS3>(), faults), sp.GetRequiredService<IOptions<S3Options>>());
        var copies = ActivatorUtilities.CreateInstance<PhotoCopies>(sp, storage);
        var handler = (IMessageHandler)ActivatorUtilities.CreateInstance(sp, registration.HandlerType, copies);
        await handler.HandleAsync(new InboundMessage(Guid.NewGuid(), QueueNames.Publishing, PublishingStore.MessageManifestDirty, w.Tenant,
            JsonSerializer.Serialize(new ManifestDirtyMessage(w.Downtown), JsonSerializerOptions.Web), 1), Ct);
        return true;
    });

    private Task<T> InTenantAsync<T>(Guid tenant, Func<IServiceProvider, Task<T>> action) => new ManifestLab(Worker, db).InTenantAsync(tenant, action);

    private Task<PublishingRepairs> SweepAsync(PublishWorld w) =>
        Worker.Services.GetRequiredService<PublishingReconciler>().RunOnceAsync(t => t == w.Tenant, Ct);

    private static Task<HttpResponseMessage> UpdateLocationAsync(PublishWorld w, object body) =>
        w.Owner.SendAsync(HttpMethod.Put, $"/api/locations/{w.Downtown}", w.Tenant, body);

    private static Task<TenancyEndpoints.LocationResponse> LocationAsync(PublishWorld w, Guid location) =>
        w.Owner.GetJsonAsync<TenancyEndpoints.LocationResponse>($"/api/locations/{location}", w.Tenant);

    private static Task<PublishedVersionListResponse> VersionsAsync(PublishWorld w, RouteMenu menu) =>
        w.Owner.GetJsonAsync<PublishedVersionListResponse>($"/api/menus/{menu.Id}/versions", w.Tenant);

    private static async Task<HttpResponseMessage> PutDraftAsync(PublishWorld w, RouteMenu menu, string url, Dictionary<string, object?> body)
    {
        body["draftVersion"] = await DraftVersionAsync(w, menu.Id);
        return await w.Owner.SendAsync(HttpMethod.Put, url, w.Tenant, body);
    }

    private static async Task RenameAsync(PublishWorld w, RouteMenu menu, string name) =>
        AssertStatus(HttpStatusCode.OK, await PutDraftAsync(w, menu, $"/api/menus/{menu.Id}", new() { ["name"] = MenuChangeRoutes.Text(name) }));

    private static async Task SetItemAsync(PublishWorld w, Guid item, Guid? photo)
    {
        var version = (await w.Owner.GetJsonAsync<ItemResponse>($"/api/catalog/items/{item}", w.Tenant)).Version;
        AssertStatus(HttpStatusCode.OK, await w.Owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item}", w.Tenant, CatalogBodies.Item("Pizza", version: version, imageAssetId: photo)));
    }

    private static async Task AddSizesAsync(PublishWorld w, Guid item)
    {
        var version = (await w.Owner.GetJsonAsync<ItemResponse>($"/api/catalog/items/{item}", w.Tenant)).Version;
        AssertStatus(HttpStatusCode.OK, await w.Owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item}", w.Tenant, new
        {
            name = MenuChangeRoutes.Text("With sizes"),
            variants = new[]
            {
                new { name = MenuChangeRoutes.Text("Small"), price = new { amount = 500 } },
                new { name = MenuChangeRoutes.Text("Large"), price = new { amount = 900 } },
            },
            version,
        }));
    }

    private static async Task<List<string>> CopiesAsync(Guid tenant) =>
        [.. ((await S3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = ManifestLab.Bucket, Prefix = PhotoStorage.TenantPrefix(tenant) }, Ct)).S3Objects ?? [])
            .Select(o => o.Key).Order(StringComparer.Ordinal)];

    /// <summary>The public addresses of the photo's sizes.</summary>
    private async Task<List<string>> RenditionsAsync(PublishWorld w, Guid photo) =>
        [.. (await InTenantAsync(w.Tenant, sp => sp.GetRequiredService<IMediaApi>().GetReadyImagesAsync([photo], Ct))).Single().Renditions
            .Select(r => PhotoStorage.Key(w.Tenant, photo, r.Key)).Order(StringComparer.Ordinal)];

    private static async Task<int> PrivateFilesAsync(PublishWorld w, Guid photo)
    {
        var count = 0;
        foreach (var prefix in MediaStore.AssetPrefixes(w.Tenant, photo))
        {
            count += (await S3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = LocalStackFixture.S3Options.BucketName(MediaTable.Bucket), Prefix = prefix }, Ct)).S3Objects?.Count ?? 0;
        }

        return count;
    }

    private static async Task<byte[]?> BytesAsync(string key)
    {
        using var response = await S3.GetObjectAsync(ManifestLab.Bucket, key, Ct);
        using var buffer = new MemoryStream();
        await response.ResponseStream.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }

    private static Task<Amazon.DynamoDBv2.Model.UpdateItemResponse> RemoveAttributeAsync(string pk, string sk, string attribute) =>
        MenuX.IntegrationTests.Dynamo.DynamoDbFixture.Current.Client.UpdateItemAsync(new Amazon.DynamoDBv2.Model.UpdateItemRequest
        {
            TableName = MenuX.IntegrationTests.Dynamo.DynamoDbFixture.Table(PublishingTable.Name),
            Key = new() { ["PK"] = new(pk), ["SK"] = new(sk) },
            UpdateExpression = "REMOVE #a",
            ExpressionAttributeNames = new() { ["#a"] = attribute },
        }, Ct);
}
