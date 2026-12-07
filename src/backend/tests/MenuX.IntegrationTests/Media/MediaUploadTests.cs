using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Amazon.S3.Model;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Media.Application;
using MenuX.Media.Domain;
using MenuX.Media.Endpoints;
using MenuX.Media.Infrastructure;
using MenuX.Media.Processing;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using static MenuX.IntegrationTests.Media.MediaOutboxProbe;

namespace MenuX.IntegrationTests.Media;

/// <summary>
/// Media uploads end to end on LocalStack S3 + SQS and DynamoDB Local (FR-MEDIA-01…04): presigned upload,
/// confirmation with the outbox in the same transaction, DynamoDB outbox relay → SQS → processing, usage
/// accounting that survives retries and duplicates, plan-based limits, reconciliation and deletion.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class MediaUploadTests(PostgresFixture db, LocalStackFixture localStack) : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ApiFactory _api = new(db);
    private readonly HttpClient _s3Http = new();

    public void Dispose()
    {
        _api.Dispose();
        _s3Http.Dispose();
    }

    [Theory]
    [InlineData("http://localhost:4566/menux-local-media/t/a/source?X-Amz-Signature=ab%2Fc", "", "http://localhost:4566/menux-local-media/t/a/source?X-Amz-Signature=ab%2Fc")]
    [InlineData("http://localhost:4566/menux-local-media/t/a/source?X-Amz-Signature=ab%2Fc", "/s3", "/s3/menux-local-media/t/a/source?X-Amz-Signature=ab%2Fc")]
    [InlineData("http://localhost:4566/b/k?q=1", "https://localhost:4200/s3/", "https://localhost:4200/s3/b/k?q=1")]
    public void Local_upload_base_url_keeps_the_signed_path_and_query(string presigned, string baseUrl, string expected) =>
        Assert.Equal(expected, MediaService.BrowserUploadUrl(presigned, baseUrl));

    [Fact]
    public async Task An_upload_becomes_webp_renditions_and_its_bytes_are_counted_exactly_once()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var owner = await _api.SignInAsync("media-owner");
        var tenant = await owner.CreateTenantAsync();
        var photo = TestImages.Create(1600, 1000);

        var upload = await StartUploadAsync(owner, tenant, "image/jpeg", photo.Length);
        Assert.Equal(MediaStatus.AwaitingUpload, upload.Asset.Status);
        await PutAsync(upload, photo);

        // Confirm twice (retry / double click): same asset, counted once, one processing message.
        var first = await CompleteAsync(owner, tenant, upload.Asset.Id);
        var second = await CompleteAsync(owner, tenant, upload.Asset.Id);
        Assert.Equal(MediaStatus.Pending, first.Status);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(new StorageUsageResponse(0, photo.Length, 0, null), await UsageAsync(owner, tenant));

        // One processing job for this upload, sent once and then marked sent so it isn't sent again.
        // (Relay counts are global: other tests share the table, so check this tenant's outbox item.)
        var job = Assert.Single(await OutboxItemsAsync(tenant));
        Assert.True(await worker.RelayDynamoAsync() >= 1);
        Assert.False(await IsUnsentAsync(job));
        await worker.RelayDynamoAsync();
        Assert.Equal([job], await OutboxItemsAsync(tenant));
        Assert.False(await IsUnsentAsync(job));
        await worker.DrainAsync(QueueNames.Media);

        var ready = await owner.GetJsonAsync<MediaAssetResponse>($"/api/media/{upload.Asset.Id}", tenant);
        Assert.Equal(MediaStatus.Ready, ready.Status);
        Assert.Equal((1600, 1000), (ready.Width, ready.Height));
        Assert.Equal([(400, 250), (1200, 750)], ready.Renditions.Select(r => (r.Width, r.Height)));

        var asset = await InTenantAsync(worker, tenant, s => s.GetRequiredService<MediaStore>().GetAsync(upload.Asset.Id, Ct));
        foreach (var rendition in asset!.Renditions)
        {
            var head = await localStack.S3.GetObjectMetadataAsync(Bucket, rendition.Key, Ct);
            Assert.Equal("image/webp", head.Headers.ContentType);
            Assert.Equal(rendition.Bytes, head.ContentLength);
        }

        var stored = photo.Length + asset.Renditions.Sum(r => r.Bytes);
        Assert.Equal(stored, asset.StoredBytes);
        Assert.Equal(new StorageUsageResponse(stored, 0, 1, null), await UsageAsync(owner, tenant));

        // A duplicate or late message changes nothing (conditional transitions, no double count).
        await InTenantAsync(worker, tenant, s => HandleAsync(s, tenant, upload.Asset.Id));
        Assert.Equal(new StorageUsageResponse(stored, 0, 1, null), await UsageAsync(owner, tenant));
        Assert.True((await ReconcileAsync(worker, tenant, repair: false)).Consistent);

        // Delete: item, usage and every object version go.
        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendAsync(HttpMethod.Delete, $"/api/media/{upload.Asset.Id}", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.SendAsync(HttpMethod.Get, $"/api/media/{upload.Asset.Id}", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.SendAsync(HttpMethod.Delete, $"/api/media/{upload.Asset.Id}", tenant)).StatusCode);
        Assert.Equal(new StorageUsageResponse(0, 0, 0, null), await UsageAsync(owner, tenant));
        Assert.Equal(0, await ObjectVersionCountAsync(tenant));
        Assert.True((await ReconcileAsync(worker, tenant, repair: false)).Consistent);
    }

    [Fact]
    public async Task A_file_that_is_not_the_image_it_claims_is_rejected_and_releases_its_bytes()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var owner = await _api.SignInAsync("media-rejected");
        var tenant = await owner.CreateTenantAsync();
        var fake = "<html>not an image</html>"u8.ToArray();

        var upload = await StartUploadAsync(owner, tenant, "image/png", fake.Length);
        await PutAsync(upload, fake);
        await CompleteAsync(owner, tenant, upload.Asset.Id);
        Assert.Equal(fake.Length, (await UsageAsync(owner, tenant)).PendingBytes);

        await worker.RelayDynamoAsync();
        await worker.DrainAsync(QueueNames.Media);

        var rejected = await owner.GetJsonAsync<MediaAssetResponse>($"/api/media/{upload.Asset.Id}", tenant);
        Assert.Equal(MediaStatus.Rejected, rejected.Status);
        Assert.Equal(RejectReasons.UnsupportedType, rejected.RejectReason);
        Assert.Empty(rejected.Renditions);
        Assert.Equal(new StorageUsageResponse(0, 0, 0, null), await UsageAsync(owner, tenant));
        Assert.Equal(0, await ObjectVersionCountAsync(tenant)); // the source is not kept
        Assert.True((await ReconcileAsync(worker, tenant, repair: false)).Consistent);

        // Rejected assets can be deleted; nothing was counted, so nothing changes.
        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendAsync(HttpMethod.Delete, $"/api/media/{upload.Asset.Id}", tenant)).StatusCode);
        Assert.Equal(new StorageUsageResponse(0, 0, 0, null), await UsageAsync(owner, tenant));
    }

    [Fact]
    public async Task Uploads_are_validated_and_assets_in_processing_cannot_be_deleted()
    {
        using var owner = await _api.SignInAsync("media-validation");
        var tenant = await owner.CreateTenantAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await owner.SendAsync(HttpMethod.Post, "/api/media/uploads", tenant, new { contentType = "image/gif", bytes = 10 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.SendAsync(HttpMethod.Post, "/api/media/uploads", tenant, new { contentType = "image/png", bytes = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.SendAsync(HttpMethod.Post, "/api/media/uploads", tenant, new { contentType = "image/png", bytes = 10L * 1024 * 1024 + 1 })).StatusCode);

        // Confirming before the file is uploaded: refused, nothing counted.
        var upload = await StartUploadAsync(owner, tenant, "image/png", 100);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.SendAsync(HttpMethod.Post, $"/api/media/{upload.Asset.Id}/complete", tenant)).StatusCode);
        Assert.Equal(new StorageUsageResponse(0, 0, 0, null), await UsageAsync(owner, tenant));

        // The presigned URL is bound to the declared content type (signed header).
        using (var wrongType = new ByteArrayContent(new byte[100]))
        {
            wrongType.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            Assert.Equal(HttpStatusCode.Forbidden, (await _s3Http.PutAsync(new Uri(upload.UploadUrl), wrongType, Ct)).StatusCode);
        }

        // Pending (not yet processed): delete is refused with asset_busy.
        await PutAsync(upload, new byte[100]);
        await CompleteAsync(owner, tenant, upload.Asset.Id);
        var busy = await owner.SendAsync(HttpMethod.Delete, $"/api/media/{upload.Asset.Id}", tenant);
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.Contains(MediaService.AssetBusyCode, await busy.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // The list shows the asset.
        var page = await owner.GetJsonAsync<MediaPageResponse>("/api/media", tenant);
        Assert.Contains(page.Items, a => a.Id == upload.Asset.Id);
    }

    [Fact]
    public async Task Without_a_configured_limit_storage_is_unlimited_and_a_plan_limit_is_enforced_atomically()
    {
        using var unlimited = await _api.SignInAsync("media-unlimited");
        var free = await unlimited.CreateTenantAsync();
        Assert.Null((await UsageAsync(unlimited, free)).LimitBytes);

        // A limit for the tenants' plan key, set only through configuration (no value is decided yet).
        const long limit = 1500;
        using var limitedApi = new ApiFactory(db, services => services.Configure<MediaOptions>(o => o.StorageLimits["pilot"] = limit));
        using var owner = await limitedApi.SignInAsync("media-limited");
        var tenant = await owner.CreateTenantAsync();
        Assert.Equal(limit, (await UsageAsync(owner, tenant)).LimitBytes);

        // Each upload fits alone, not both: confirmed at the same time, exactly one wins.
        var a = await StartUploadAsync(owner, tenant, "image/png", 1000);
        var b = await StartUploadAsync(owner, tenant, "image/png", 1000);
        await PutAsync(a, new byte[1000]);
        await PutAsync(b, new byte[1000]);
        var results = await Task.WhenAll(
            owner.SendAsync(HttpMethod.Post, $"/api/media/{a.Asset.Id}/complete", tenant),
            owner.SendAsync(HttpMethod.Post, $"/api/media/{b.Asset.Id}/complete", tenant));
        Assert.Equal([HttpStatusCode.Accepted, HttpStatusCode.Conflict], results.Select(r => r.StatusCode).Order());
        var refused = results.Single(r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Contains("storage_limit_reached", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(1000, (await UsageAsync(owner, tenant)).PendingBytes);

        // New uploads are checked against the limit before a URL is issued.
        Assert.Equal(HttpStatusCode.Conflict, (await owner.SendAsync(HttpMethod.Post, "/api/media/uploads", tenant, new { contentType = "image/png", bytes = 600 })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await owner.SendAsync(HttpMethod.Post, "/api/media/uploads", tenant, new { contentType = "image/png", bytes = 400 })).StatusCode);
    }

    [Fact]
    public async Task Reconciliation_detects_drift_and_orphans_and_repairs_the_counters()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack,
            services => services.Configure<MediaOptions>(o => o.OrphanGraceHours = -1)); // every orphan counts as stale
        using var owner = await _api.SignInAsync("media-reconcile");
        var tenant = await owner.CreateTenantAsync();
        var photo = TestImages.Create(800, 600, SKEncodedImageFormat.Png);
        var upload = await StartUploadAsync(owner, tenant, "image/png", photo.Length);
        await PutAsync(upload, photo);
        await CompleteAsync(owner, tenant, upload.Asset.Id);
        await worker.RelayDynamoAsync();
        await worker.DrainAsync(QueueNames.Media);
        var truth = await UsageAsync(owner, tenant);

        // Drift: wrong counters, and a file nothing references (e.g. a delete that failed halfway).
        await InTenantAsync(worker, tenant, async s =>
        {
            var store = s.GetRequiredService<MediaStore>();
            var (_, revision) = await store.GetUsageAsync(Ct);
            Assert.True(await store.RepairUsageAsync(new StorageUsage(5, 7, 9), revision, Ct));
        });
        var orphan = MediaStore.RenditionKey(tenant, Guid.CreateVersion7(), 400);
        await localStack.S3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = orphan, ContentBody = "left behind" }, Ct);

        var report = await ReconcileAsync(worker, tenant, repair: false);
        Assert.False(report.Consistent);
        Assert.False(report.CountersMatch);
        Assert.Equal(new StorageUsage(truth.StoredBytes, 0, 1), report.Computed);
        Assert.Equal([orphan], report.OrphanObjects);
        Assert.Empty(report.MissingObjects);

        var repaired = await ReconcileAsync(worker, tenant, repair: true);
        Assert.True(repaired.Repaired);
        Assert.Equal(1, repaired.OrphanVersionsDeleted);
        Assert.Equal(truth, await UsageAsync(owner, tenant));
        Assert.True((await ReconcileAsync(worker, tenant, repair: false)).Consistent);

        // A missing rendition is reported (it can't be repaired by counting).
        var asset = await InTenantAsync(worker, tenant, s => s.GetRequiredService<MediaStore>().GetAsync(upload.Asset.Id, Ct));
        var lost = asset!.Renditions[0].Key;
        await localStack.S3.DeleteObjectAsync(Bucket, lost, Ct);
        Assert.Equal([lost], (await ReconcileAsync(worker, tenant, repair: false)).MissingObjects);
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private static string Bucket => LocalStackFixture.S3Options.BucketName(MediaTable.Bucket);

    private static async Task<UploadResponse> StartUploadAsync(ApiClient client, Guid tenant, string contentType, long bytes)
    {
        var response = await client.SendAsync(HttpMethod.Post, "/api/media/uploads", tenant, new { contentType, bytes });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<UploadResponse>(Ct))!;
    }

    private async Task PutAsync(UploadResponse upload, byte[] file)
    {
        using var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue(upload.Headers["Content-Type"]);
        var response = await _s3Http.PutAsync(new Uri(upload.UploadUrl), content, Ct);
        Assert.True(response.IsSuccessStatusCode, $"Presigned PUT failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
    }

    private static async Task<MediaAssetResponse> CompleteAsync(ApiClient client, Guid tenant, Guid assetId)
    {
        var response = await client.SendAsync(HttpMethod.Post, $"/api/media/{assetId}/complete", tenant);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MediaAssetResponse>(Ct))!;
    }

    private static Task<StorageUsageResponse> UsageAsync(ApiClient client, Guid tenant) =>
        client.GetJsonAsync<StorageUsageResponse>("/api/media/usage", tenant);

    private static Task<UsageReconciliationReport> ReconcileAsync(WorkerHarness worker, Guid tenant, bool repair) =>
        InTenantAsync(worker, tenant, s => s.GetRequiredService<MediaUsageReconciler>().ReconcileAsync(repair, Ct));

    private static Task HandleAsync(IServiceProvider services, Guid tenant, Guid assetId) =>
        services.GetRequiredService<ProcessAssetHandler>().HandleAsync(
            new InboundMessage(Guid.NewGuid(), QueueNames.Media, MediaStore.MessageProcessAsset, tenant, $"{{\"assetId\":\"{assetId}\"}}", 1), Ct);

    private static async Task<T> InTenantAsync<T>(WorkerHarness worker, Guid tenant, Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = worker.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
        return await action(scope.ServiceProvider);
    }

    private static Task<bool> InTenantAsync(WorkerHarness worker, Guid tenant, Func<IServiceProvider, Task> action) =>
        InTenantAsync(worker, tenant, async s =>
        {
            await action(s);
            return true;
        });

    private async Task<int> ObjectVersionCountAsync(Guid tenant) =>
        (await localStack.S3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, Prefix = MediaStore.TenantPrefix(tenant) }, Ct)).Versions?.Count ?? 0;
}
