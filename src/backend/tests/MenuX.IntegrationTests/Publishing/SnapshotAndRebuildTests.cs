using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Amazon.S3.Model;
using MenuX.Infrastructure.Hosting;
using MenuX.Infrastructure.Storage;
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
/// Slice 6d (doc 13 §1i D6-16, D6-17; doc 10 §12.2 group 5, recovery): published snapshots are stored content, not
/// rebuildable files: the bucket keeps old versions, a missing live snapshot raises an alarm without hiding the menu,
/// and it is restored only from an earlier version with the same checksum, never recreated. The public files are
/// rebuilt from the database by the <c>rebuild-public-files</c> worker command, for one business or all, identically,
/// idempotently, and never for a business being deleted.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class SnapshotAndRebuildTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WorkerHarness Worker => host.Worker;

    // ---------------------------------------------------------------- snapshots (D6-16)

    [Fact]
    public async Task The_snapshot_bucket_keeps_old_versions_and_a_bucket_without_versioning_is_reported()
    {
        host.Reset();
        await using var scope = Worker.Services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<SnapshotStorage>().IsVersioningEnabledAsync(Ct));

        var prefix = $"menux-nv{Guid.NewGuid():N}"[..20];
        var unversioned = new SnapshotStorage(LocalStackFixture.Current.S3, Options.Create(new S3Options { BucketPrefix = prefix }));
        await LocalStackFixture.Current.S3.PutBucketAsync(new PutBucketRequest { BucketName = unversioned.BucketName }, Ct);
        try
        {
            Assert.False(await unversioned.IsVersioningEnabledAsync(Ct));
        }
        finally
        {
            await LocalStackFixture.Current.S3.DeleteBucketAsync(unversioned.BucketName, Ct);
        }
    }

    [Fact]
    public async Task A_missing_live_snapshot_raises_an_alarm_and_the_menu_stays_listed()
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
        bool Mine(Guid t) => t == w.Tenant || t == other.Tenant;

        var guard = Worker.Services.GetRequiredService<SnapshotGuard>();
        Assert.Empty((await guard.CheckAsync(Mine, Ct)).Missing);

        var (key, _) = await SnapshotOfAsync(w.Tenant, menu.Id);
        await LocalStackFixture.Current.S3.DeleteObjectAsync(ManifestLab.Bucket, key, Ct); // a delete marker; the version stays

        var check = await guard.CheckAsync(Mine, Ct);
        Assert.True(check.VersioningEnabled);
        var missing = Assert.Single(check.Missing); // the other business's snapshot is fine
        Assert.Equal((w.Tenant, menu.Id, 1L, key), (missing.TenantId, missing.MenuId, missing.PublishNumber, missing.SnapshotKey));

        // The reconciler reports it and repairs nothing; the menu is not hidden, not even after a rebuild.
        var pass = await Worker.Services.GetRequiredService<PublishingReconciler>().RunOnceAsync(t => t == w.Tenant, Ct);
        Assert.Equal(0, pass.Total);
        Assert.Single(pass.Snapshots!.Missing);
        await Worker.Services.GetRequiredService<PublicFilesRebuild>().RunAsync(w.Tenant, Ct);
        await SettleAsync(Worker, w.Tenant);
        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            var file = await ManifestLab.FileAsync(w.Tenant, location);
            Assert.Equal([menu.Id.ToString("D")], file!.Json["menus"]!.AsArray().Select(m => m!["menuId"]!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task A_deleted_snapshot_is_restored_from_its_earlier_version_and_never_from_other_content()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var kept = await MenuAsync(w, w.Downtown);
        var lost = await MenuAsync(w, w.Airport);
        await RequestAsync(w, kept.Id);
        await RequestAsync(w, lost.Id);
        await SettleAsync(Worker, w.Tenant);
        var (keptKey, keptChecksum) = await SnapshotOfAsync(w.Tenant, kept.Id);
        var (lostKey, _) = await SnapshotOfAsync(w.Tenant, lost.Id);

        // "kept": deleted, its version is still in the bucket. "lost": every version gone, then other bytes stored
        // under its name and deleted again, so the only earlier version has the wrong content.
        await LocalStackFixture.Current.S3.DeleteObjectAsync(ManifestLab.Bucket, keptKey, Ct);
        await DeleteEveryVersionAsync(lostKey);
        await LocalStackFixture.Current.S3.PutObjectAsync(new PutObjectRequest { BucketName = ManifestLab.Bucket, Key = lostKey, ContentBody = "{\"other\":true}" }, Ct);
        await LocalStackFixture.Current.S3.DeleteObjectAsync(ManifestLab.Bucket, lostKey, Ct);

        var (code, text) = await CommandAsync("restore-snapshots", "--business", w.Tenant.ToString());
        Assert.Equal(1, code); // one snapshot could not be restored
        Assert.Contains("Restored 1 snapshot(s); 1 could not be restored.", text, StringComparison.Ordinal);
        Assert.Contains($"menu {lost.Id}, version 1: republish this menu.", text, StringComparison.Ordinal);

        Assert.True(StoredSnapshot.Matches((await BytesAsync(keptKey))!, keptChecksum)); // the published bytes, not rebuilt ones
        Assert.Null(await BytesAsync(lostKey)); // never restored with other content
        var check = await Worker.Services.GetRequiredService<SnapshotGuard>().CheckAsync(t => t == w.Tenant, Ct);
        Assert.Equal([lost.Id], check.Missing.Select(m => m.MenuId));

        // Repeatable: nothing more to restore, the lost one is reported again.
        (code, text) = await CommandAsync("restore-snapshots", "--business", w.Tenant.ToString());
        Assert.Equal(1, code);
        Assert.Contains("Restored 0 snapshot(s); 1 could not be restored.", text, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- rebuild (D6-17)

    [Fact]
    public async Task Rebuilding_recreates_the_public_files_exactly_and_skips_a_business_being_deleted()
    {
        host.Reset();
        var active = await WorldAsync(db, host.Api);
        var suspended = await WorldAsync(db, host.Api);
        var deleting = await WorldAsync(db, host.Api);
        var both = await MenuAsync(active, active.Downtown, active.Airport);
        var offline = await MenuAsync(active, active.Downtown);
        var s = await MenuAsync(suspended, suspended.Downtown);
        var d = await MenuAsync(deleting, deleting.Downtown);
        foreach (var (world, menu) in new[] { (active, both.Id), (active, offline.Id), (suspended, s.Id), (deleting, d.Id) })
        {
            await RequestAsync(world, menu);
        }

        // QR codes (slice 6e): active and revoked ones, and a code of each other business.
        var activeCode = await QrAsync(active, active.Downtown, "rebuild-qr-1");
        var revokedCode = await QrAsync(active, active.Airport, "rebuild-qr-2");
        Assert.Equal(HttpStatusCode.OK, (await active.Owner.SendAsync(HttpMethod.Post, $"/api/qr-codes/{revokedCode}/revoke", active.Tenant)).StatusCode);
        var suspendedCode = await QrAsync(suspended, suspended.Downtown, "rebuild-qr-3");
        var deletingCode = await QrAsync(deleting, deleting.Downtown, "rebuild-qr-4");

        foreach (var world in new[] { active, suspended, deleting })
        {
            await SettleAsync(Worker, world.Tenant);
        }

        await RequestUnpublishAsync(active, offline.Id); // an offline menu: listed nowhere
        await TestDb.SetTenantStatusAsync(db, suspended.Tenant, TenantStatuses.Suspended);
        await SettleAsync(Worker, active.Tenant);
        await SettleAsync(Worker, suspended.Tenant);
        await TestDb.SetTenantStatusAsync(db, deleting.Tenant, TenantStatuses.Deleting);
        await SettleAsync(Worker, deleting.Tenant);

        // The takedown marked every location of the suspended business, so both have a "taken down" file.
        var files = new[]
        {
            (active, active.Downtown), (active, active.Airport), (suspended, suspended.Downtown), (suspended, suspended.Airport), (deleting, deleting.Downtown),
        };
        var before = new Dictionary<Guid, string?>();
        foreach (var (world, location) in files)
        {
            before[location] = Comparable(await ManifestLab.FileAsync(world.Tenant, location));
        }

        Assert.Equal(ManifestDocument.Unavailable, (await ManifestLab.FileAsync(suspended.Tenant, suspended.Downtown))!.Status);
        Assert.Null(await ManifestLab.FileAsync(active.Tenant, Guid.NewGuid()));
        var neverPublished = await active.Owner.CreateLocationAsync(active.Tenant, "never");
        var deletingManifest = await ManifestStateAsync(deleting.Tenant, deleting.Downtown);
        string[] activeRouteFiles =
        [
            PublicRouteStorage.QrKey(activeCode), PublicRouteStorage.QrKey(revokedCode),
            PublicRouteStorage.RouteKey(await SlugAsync(active), "downtown"), PublicRouteStorage.RouteKey(await SlugAsync(active), "airport"),
        ];
        string[] suspendedRouteFiles = [PublicRouteStorage.QrKey(suspendedCode), PublicRouteStorage.RouteKey(await SlugAsync(suspended), "downtown")];
        string[] deletingRouteFiles = [PublicRouteStorage.QrKey(deletingCode), PublicRouteStorage.RouteKey(await SlugAsync(deleting), "downtown")];
        var routeBefore = new Dictionary<string, string?>();
        foreach (var key in activeRouteFiles.Concat(suspendedRouteFiles))
        {
            routeBefore[key] = await TextAsync(key);
        }

        Assert.Equal("""{"status":"revoked"}""", routeBefore[PublicRouteStorage.QrKey(revokedCode)]);
        Assert.Contains("\"status\":\"active\"", routeBefore[PublicRouteStorage.QrKey(suspendedCode)], StringComparison.Ordinal); // points to the taken-down manifest

        foreach (var (world, location) in files)
        {
            await LocalStackFixture.Current.S3.DeleteObjectAsync(ManifestLab.Bucket, ManifestStorage.Key(world.Tenant, location), Ct);
        }

        foreach (var key in activeRouteFiles.Concat(suspendedRouteFiles).Concat(deletingRouteFiles))
        {
            await LocalStackFixture.Current.S3.DeleteObjectAsync(ManifestLab.Bucket, key, Ct);
        }

        // One business: only its files come back.
        var (code, text) = await CommandAsync("rebuild-public-files", $"--business={active.Tenant}");
        Assert.Equal(0, code);
        Assert.Contains("Marked 2 location(s) of 1 business(es)", text, StringComparison.Ordinal);
        await SettleAsync(Worker, active.Tenant);
        Assert.Equal(before[active.Downtown], Comparable(await ManifestLab.FileAsync(active.Tenant, active.Downtown)));
        Assert.Equal(before[active.Airport], Comparable(await ManifestLab.FileAsync(active.Tenant, active.Airport)));
        Assert.Null(await ManifestLab.FileAsync(suspended.Tenant, suspended.Downtown));
        Assert.Null(await ManifestLab.FileAsync(suspended.Tenant, suspended.Airport));
        Assert.Null(await ManifestLab.FileAsync(active.Tenant, neverPublished)); // never had a public file: none made
        foreach (var key in activeRouteFiles)
        {
            Assert.Equal(routeBefore[key], await TextAsync(key));
        }

        Assert.Null(await TextAsync(suspendedRouteFiles[0]));

        // All businesses (limited to this test's, as the reconcilers are in tests), twice: the same files.
        bool Mine(Guid t) => t == active.Tenant || t == suspended.Tenant || t == deleting.Tenant;
        var rebuild = Worker.Services.GetRequiredService<PublicFilesRebuild>();
        for (var run = 0; run < 2; run++)
        {
            var result = await rebuild.RunAsync(null, Ct, Mine);
            Assert.Equal((2, 4, 6), (result.Businesses, result.Locations, result.RouteFiles)); // the business being deleted isn't counted
            await SettleAsync(Worker, active.Tenant);
            await SettleAsync(Worker, suspended.Tenant);
            foreach (var (world, location) in files.Where(f => f.Item1 != deleting))
            {
                Assert.Equal(before[location], Comparable(await ManifestLab.FileAsync(world.Tenant, location)));
            }

            foreach (var key in activeRouteFiles.Concat(suspendedRouteFiles))
            {
                Assert.Equal(routeBefore[key], await TextAsync(key));
            }

            foreach (var key in deletingRouteFiles)
            {
                Assert.Null(await TextAsync(key)); // never re-created for a business being deleted
            }
        }

        Assert.Equal(ManifestDocument.Unavailable, (await ManifestLab.FileAsync(suspended.Tenant, suspended.Downtown))!.Status); // stays taken down
        Assert.Null(await ManifestLab.FileAsync(deleting.Tenant, deleting.Downtown)); // its purge removes files; never re-created
        Assert.Equal(deletingManifest, await ManifestStateAsync(deleting.Tenant, deleting.Downtown)); // not even marked

        (code, text) = await CommandAsync("rebuild-public-files", "--business", deleting.Tenant.ToString());
        Assert.Equal((1, $"Business {deleting.Tenant} not rebuilt: status deleting."), (code, text.Trim()));
        var unknown = Guid.NewGuid();
        (code, text) = await CommandAsync("rebuild-public-files", "--business", unknown.ToString());
        Assert.Equal((1, $"Business {unknown} not rebuilt: not found."), (code, text.Trim()));
    }

    [Fact]
    public async Task The_worker_lists_its_commands_and_refuses_unknown_ones_and_bad_options()
    {
        var (code, text) = await CommandAsync("--help");
        Assert.Equal(0, code);
        Assert.Contains("rebuild-public-files [--business <id>]", text, StringComparison.Ordinal);
        Assert.Contains("restore-snapshots [--business <id>]", text, StringComparison.Ordinal);

        Assert.Equal(2, (await CommandAsync("rebuild-everything")).Code);
        Assert.Equal((2, "--business needs a business ID (a GUID)."), Trim(await CommandAsync("rebuild-public-files", "--business", "my-cafe")));
        Assert.Equal((2, "Unknown option '--force'."), Trim(await CommandAsync("rebuild-public-files", "--force")));
        Assert.True(WorkerCommandRunner.IsCommand(["rebuild-public-files"]));
        Assert.False(WorkerCommandRunner.IsCommand([]));
        Assert.False(WorkerCommandRunner.IsCommand(["--Sqs:QueuePrefix=x"])); // settings still start the worker

        static (int, string) Trim((int Code, string Text) result) => (result.Code, result.Text.Trim());
    }

    // ---------------------------------------------------------------- helpers

    private async Task<(int Code, string Text)> CommandAsync(params string[] args)
    {
        await using var output = new StringWriter();
        var code = await WorkerCommandRunner.RunAsync(Worker.Services, args, output, Ct);
        return (code, output.ToString());
    }

    /// <summary>The file as guests get it, without the build generation (which a rebuild increases).</summary>
    private static string? Comparable(ManifestFile? file)
    {
        if (file is null)
        {
            return null;
        }

        var json = (JsonObject)file.Json.DeepClone();
        json.Remove("generation");
        return json.ToJsonString();
    }

    private static async Task<(string Key, string Checksum)> SnapshotOfAsync(Guid tenant, Guid menuId)
    {
        var current = (await ItemAsync(MenuPk(tenant, menuId), "CURRENT"))!;
        return (current["snapshotKey"].S, current["checksum"].S);
    }

    private static async Task<string> ManifestStateAsync(Guid tenant, Guid location)
    {
        var item = await ItemAsync(LocationPk(tenant, location), "MANIFEST");
        return item is null ? "none" : string.Join(";", item.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={a.Value.S ?? a.Value.N ?? a.Value.BOOL?.ToString()}"));
    }

    private static async Task<byte[]?> BytesAsync(string key)
    {
        try
        {
            using var response = await LocalStackFixture.Current.S3.GetObjectAsync(ManifestLab.Bucket, key, Ct);
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer, Ct);
            return buffer.ToArray();
        }
        catch (Amazon.S3.AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static async Task DeleteEveryVersionAsync(string key)
    {
        var versions = await LocalStackFixture.Current.S3.ListVersionsAsync(new ListVersionsRequest { BucketName = ManifestLab.Bucket, Prefix = key }, Ct);
        foreach (var version in (versions.Versions ?? []).Where(v => v.Key == key))
        {
            await LocalStackFixture.Current.S3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = ManifestLab.Bucket, Key = key, VersionId = version.VersionId }, Ct);
        }
    }

    private static async Task<string> QrAsync(PublishWorld w, Guid location, string key)
    {
        var response = await w.Owner.SendAsync(HttpMethod.Post, $"/api/locations/{location}/qr-codes", w.Tenant, new { name = "Table 1" },
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = key });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MenuX.Publishing.Endpoints.QrCodeResponse>(Ct))!.Code;
    }

    private async Task<string> SlugAsync(PublishWorld w) =>
        await Sql.ScalarAsync<string>(db.AdminConnectionString, "SELECT slug::text FROM tenancy.tenants WHERE id = @t", ("t", w.Tenant));

    private static async Task<string?> TextAsync(string key)
    {
        try
        {
            using var response = await LocalStackFixture.Current.S3.GetObjectAsync(ManifestLab.Bucket, key, Ct);
            using var reader = new StreamReader(response.ResponseStream);
            return await reader.ReadToEndAsync(Ct);
        }
        catch (Amazon.S3.AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
