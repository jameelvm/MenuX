using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Amazon.DynamoDBv2.Model;
using Amazon.S3.Model;
using Amazon.SQS;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.IntegrationTests.Worker;
using MenuX.Media;
using MenuX.Media.Application;
using MenuX.Media.Domain;
using MenuX.Media.Endpoints;
using MenuX.Media.Infrastructure;
using MenuX.Media.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace MenuX.IntegrationTests.Media;

/// <summary>
/// Slice-3 review (2026-12-06): recovery and consistency guarantees of the media pipeline, part of the
/// protected groups (doc 10 §12.2: consistency, tenant isolation, recovery). Durable enqueue through the
/// DynamoDB outbox (ADR-18 §3), at-least-once relay, crashed and failing workers, reconciliation next to
/// in-flight uploads, and late workers after a tenant's media was purged.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class MediaRecoveryTests(PostgresFixture db, LocalStackFixture localStack) : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ApiFactory _api = new(db);
    private readonly HttpClient _s3Http = new();

    public void Dispose()
    {
        _api.Dispose();
        _s3Http.Dispose();
    }

    [Fact]
    public async Task The_processing_job_is_committed_with_the_upload_and_survives_an_SQS_outage_and_a_relay_crash()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var owner = await _api.SignInAsync("media-durable");
        var tenant = await owner.CreateTenantAsync();
        var photo = TestImages.Create(900, 600);
        var asset = await UploadAndConfirmAsync(owner, tenant, "image/jpeg", photo);

        // Committed with the status change, before any relay ran: the job can't be lost.
        var outboxKey = Assert.Single(await OutboxItemsAsync(tenant));
        Assert.True(await IsUnsentAsync(outboxKey));

        // SQS unreachable: the relay pass fails and the item stays unsent.
        using (var deadSqs = new AmazonSQSClient(new Amazon.Runtime.BasicAWSCredentials("test", "test"),
            new AmazonSQSConfig { ServiceURL = "http://127.0.0.1:9", MaxErrorRetry = 0, Timeout = TimeSpan.FromSeconds(2) }))
        {
            var options = worker.Services.GetRequiredService<IOptions<SqsOptions>>();
            var brokenRelay = new DynamoOutboxRelay(
                worker.Services.GetRequiredService<Amazon.DynamoDBv2.IAmazonDynamoDB>(), deadSqs, new SqsQueueDirectory(deadSqs, options),
                worker.Services.GetRequiredService<DynamoTableRegistry>(), worker.Services.GetRequiredService<IOptions<DynamoOptions>>(),
                worker.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<DynamoOutboxRelay>.Instance);
            await Assert.ThrowsAnyAsync<Exception>(() => brokenRelay.RelayOnceAsync(Ct));
        }

        Assert.True(await IsUnsentAsync(outboxKey));
        Assert.Equal(MediaStatus.Pending, (await GetAsync(owner, tenant, asset.Id)).Status);

        // SQS back: the next pass sends it.
        Assert.True(await worker.RelayDynamoAsync() >= 1);
        Assert.False(await IsUnsentAsync(outboxKey));

        // Crash after sending but before marking sent: the relay sends again (at least once).
        await RearmAsync(tenant, outboxKey);
        Assert.True(await worker.RelayDynamoAsync() >= 1);
        Assert.Equal(2, await worker.DrainAsync(QueueNames.Media)); // the original and the duplicate

        var ready = await GetAsync(owner, tenant, asset.Id);
        Assert.Equal(MediaStatus.Ready, ready.Status);
        var usage = await UsageAsync(owner, tenant);
        Assert.Equal((0L, 1L), (usage.PendingBytes, usage.AssetCount)); // counted once
        Assert.True((await ReconcileAsync(worker, tenant, repair: false)).Consistent);
    }

    [Fact]
    public async Task Crashed_and_failing_workers_never_double_count_and_a_live_lease_is_respected()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var owner = await _api.SignInAsync("media-retries");
        var tenant = await owner.CreateTenantAsync();

        // 1. A worker crashed holding the lease (expired): the redelivered message reclaims and finishes.
        var crashedPhoto = TestImages.Create(1300, 700);
        var crashed = await UploadAndConfirmAsync(owner, tenant, "image/jpeg", crashedPhoto);
        await InTenantAsync(worker, tenant, async s =>
        {
            var store = s.GetRequiredService<MediaStore>();
            await store.ClaimAsync((await store.GetAsync(crashed.Id, Ct))!, "crashed-worker", DateTimeOffset.UtcNow.AddSeconds(-1), Ct);
        });

        // 2. A live lease held by another worker: the message is retried later, nothing changes.
        var busyPhoto = TestImages.Create(500, 500, SKEncodedImageFormat.Png);
        var busy = await UploadAndConfirmAsync(owner, tenant, "image/png", busyPhoto);
        await InTenantAsync(worker, tenant, async s =>
        {
            var store = s.GetRequiredService<MediaStore>();
            await store.ClaimAsync((await store.GetAsync(busy.Id, Ct))!, "other-worker", DateTimeOffset.UtcNow.AddMinutes(10), Ct);
            await Assert.ThrowsAsync<MediaLeaseHeldException>(() => HandleAsync(s, tenant, busy.Id));
        });

        // 3. Transient failures used up the attempts (claim + release, three times): rejected as processing_failed.
        var failingPhoto = TestImages.Create(600, 400);
        var failing = await UploadAndConfirmAsync(owner, tenant, "image/jpeg", failingPhoto);
        await InTenantAsync(worker, tenant, async s =>
        {
            var store = s.GetRequiredService<MediaStore>();
            for (var i = 0; i < 3; i++)
            {
                await store.ClaimAsync((await store.GetAsync(failing.Id, Ct))!, $"attempt-{i}", DateTimeOffset.UtcNow.AddMinutes(1), Ct);
                await store.ReleaseAsync((await store.GetAsync(failing.Id, Ct))!, Ct);
            }
        });

        var pendingBefore = (await UsageAsync(owner, tenant)).PendingBytes;
        Assert.Equal(crashedPhoto.Length + busyPhoto.Length + failingPhoto.Length, pendingBefore);

        await worker.RelayDynamoAsync();
        await worker.DrainAsync(QueueNames.Media, maxPolls: 40);

        var done = await GetAsync(owner, tenant, crashed.Id);
        Assert.Equal(MediaStatus.Ready, done.Status);
        Assert.Equal([400, 1200], done.Renditions.Select(r => r.Width)); // 1300 wide: both renditions

        var rejected = await GetAsync(owner, tenant, failing.Id);
        Assert.Equal((MediaStatus.Rejected, RejectReasons.ProcessingFailed), (rejected.Status, rejected.RejectReason));

        Assert.Equal(MediaStatus.Processing, (await GetAsync(owner, tenant, busy.Id)).Status);

        // Stored = source + both renditions of the ready asset; only the busy asset is still pending.
        var stored = await InTenantAsync(worker, tenant, async s => (await s.GetRequiredService<MediaStore>().GetAsync(crashed.Id, Ct))!);
        Assert.Equal(crashedPhoto.Length + stored.Renditions.Sum(r => r.Bytes), stored.StoredBytes);
        Assert.Equal(new StorageUsageResponse(stored.StoredBytes, busyPhoto.Length, 1, null), await UsageAsync(owner, tenant));
        Assert.True((await ReconcileAsync(worker, tenant, repair: false)).CountersMatch);
    }

    [Fact]
    public async Task Reconciliation_repair_never_deletes_files_of_uploads_or_processing_in_flight()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack); // default grace period
        using var owner = await _api.SignInAsync("media-reconcile-inflight");
        var tenant = await owner.CreateTenantAsync();

        // Uploaded but not confirmed yet.
        var unconfirmed = await StartUploadAsync(owner, tenant, "image/png", 300);
        await PutAsync(unconfirmed, new byte[300]);

        // Confirmed and being processed: renditions written, asset not ready yet.
        var inFlight = await UploadAndConfirmAsync(owner, tenant, "image/png", new byte[200]);
        var partial = MediaStore.RenditionKey(tenant, inFlight.Id, 400);
        await localStack.S3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = partial, ContentBody = "rendition in progress" }, Ct);

        var report = await ReconcileAsync(worker, tenant, repair: true);

        Assert.Equal(0, report.OrphanVersionsDeleted);
        Assert.Equal([partial], report.OrphanObjects); // reported, but younger than the grace period
        Assert.Empty(report.MissingObjects);
        Assert.False(report.Repaired); // counters already right
        await localStack.S3.GetObjectMetadataAsync(Bucket, partial, Ct);
        await localStack.S3.GetObjectMetadataAsync(Bucket, MediaStore.SourceKey(tenant, unconfirmed.Asset.Id), Ct);
        await localStack.S3.GetObjectMetadataAsync(Bucket, MediaStore.SourceKey(tenant, inFlight.Id), Ct);
    }

    [Fact]
    public async Task Late_messages_and_late_writes_after_a_media_purge_recreate_nothing()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var owner = await _api.SignInAsync("media-purge-race");
        var tenant = await owner.CreateTenantAsync();
        var queued = await UploadAndConfirmAsync(owner, tenant, "image/jpeg", TestImages.Create(800, 500));
        var claimedEarly = await UploadAndConfirmAsync(owner, tenant, "image/jpeg", TestImages.Create(700, 500));
        await worker.RelayDynamoAsync(); // both messages are in SQS

        // A worker had claimed one asset before the purge (its snapshot is what it would write with).
        var snapshot = await InTenantAsync(worker, tenant, async s =>
        {
            var store = s.GetRequiredService<MediaStore>();
            await store.ClaimAsync((await store.GetAsync(claimedEarly.Id, Ct))!, "late-worker", DateTimeOffset.UtcNow.AddMinutes(5), Ct);
            return (await store.GetAsync(claimedEarly.Id, Ct))!;
        });

        var purge = worker.Services.GetServices<ITenantDataPurge>().Single(p => p.ModuleKey == MediaModule.PurgeModuleKey);
        while (await purge.PurgeAsync(tenant, Ct) > 0)
        {
        }

        Assert.Equal(0, await TenantItemCountAsync(tenant));

        // Its late commit fails (the item is gone) and doesn't recreate the usage item.
        await InTenantAsync(worker, tenant, s => Assert.ThrowsAsync<ConditionalCheckFailedException>(() =>
            s.GetRequiredService<MediaStore>().MarkReadyAsync(snapshot, 700, 500, [], 1, Ct)));

        // Messages delivered after the purge find nothing to do (the tenant is still active here: worst case,
        // past the tenant gate). In production the gate already drops them: deleting tenants aren't active.
        await worker.DrainAsync(QueueNames.Media);

        Assert.Equal(0, await TenantItemCountAsync(tenant));
        Assert.Equal(0, (await localStack.S3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, Prefix = MediaStore.TenantPrefix(tenant) }, Ct)).Versions?.Count ?? 0);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.SendAsync(HttpMethod.Get, $"/api/media/{queued.Id}", tenant)).StatusCode);
    }

    [Fact]
    public async Task Messages_for_a_tenant_that_is_being_deleted_are_dropped_before_any_write()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var owner = await _api.SignInAsync("media-deleting-gate");
        var tenant = await owner.CreateTenantAsync();
        var asset = await UploadAndConfirmAsync(owner, tenant, "image/jpeg", TestImages.Create(800, 500));
        await worker.RelayDynamoAsync();

        await TestDb.SetTenantStatusAsync(db, tenant, "deleting");
        await worker.DrainAsync(QueueNames.Media);

        var unchanged = await InTenantAsync(worker, tenant, async s => (await s.GetRequiredService<MediaStore>().GetAsync(asset.Id, Ct))!);
        Assert.Equal((MediaStatus.Pending, 0), (unchanged.Status, unchanged.Renditions.Count));
        Assert.Equal(0, (await localStack.S3.ListVersionsAsync(new ListVersionsRequest
        {
            BucketName = Bucket,
            Prefix = $"t/{tenant:D}/processed/",
        }, Ct)).Versions?.Count ?? 0);

        // Read-only for its users too: no new uploads. (The API caches tenant status for up to 60 s, far
        // below the 30-minute quiet period before purges start, so a fresh host is used here.)
        using var freshApi = new ApiFactory(db);
        using var sameOwner = await freshApi.SignInAsync("media-deleting-gate");
        var refused = await sameOwner.SendAsync(HttpMethod.Post, "/api/media/uploads", tenant, new { contentType = "image/png", bytes = 10 });
        Assert.Contains(refused.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound }); // read-only, or not selectable
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private static string Bucket => LocalStackFixture.S3Options.BucketName(MediaTable.Bucket);

    private async Task<MediaAssetResponse> UploadAndConfirmAsync(ApiClient client, Guid tenant, string contentType, byte[] file)
    {
        var upload = await StartUploadAsync(client, tenant, contentType, file.Length);
        await PutAsync(upload, file);
        var response = await client.SendAsync(HttpMethod.Post, $"/api/media/{upload.Asset.Id}/complete", tenant);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MediaAssetResponse>(Ct))!;
    }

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
        Assert.True((await _s3Http.PutAsync(new Uri(upload.UploadUrl), content, Ct)).IsSuccessStatusCode);
    }

    private static Task<MediaAssetResponse> GetAsync(ApiClient client, Guid tenant, Guid id) =>
        client.GetJsonAsync<MediaAssetResponse>($"/api/media/{id}", tenant);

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

    private static async Task<List<DynamoItemKey>> OutboxItemsAsync(Guid tenant)
    {
        var response = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
        {
            TableName = DynamoDbFixture.Table(MediaTable.Name),
            KeyConditionExpression = "PK = :p",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":p"] = new($"{DynamoKeys.TenantPartition(tenant)}#OUTBOX") },
            ConsistentRead = true,
        }, Ct);
        return [.. response.Items.Select(i => new DynamoItemKey(i["PK"].S, i["SK"].S))];
    }

    private static async Task<bool> IsUnsentAsync(DynamoItemKey key)
    {
        var item = await DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = DynamoDbFixture.Table(MediaTable.Name),
            Key = new Dictionary<string, AttributeValue> { ["PK"] = new(key.Pk), ["SK"] = new(key.Sk) },
            ConsistentRead = true,
        }, Ct);
        return item.Item.ContainsKey(DynamoKeys.Gsi2Pk) && !item.Item.ContainsKey("sentAt");
    }

    /// <summary>Puts a sent outbox item back into the WorkIndex, as if the relay crashed before marking it sent.</summary>
    private static async Task RearmAsync(Guid tenant, DynamoItemKey key)
    {
        await using var services = DynamoDbFixture.Current.Services();
        var writer = DynamoDbFixture.WriterFor(services, tenant);
        await writer.ExecuteAsync(writer.Update(MediaTable.Name, key, new DynamoUpdate()
            .Set(DynamoKeys.Gsi2Pk, new AttributeValue(DynamoOutbox.WorkPartition))
            .Set(DynamoKeys.Gsi2Sk, new AttributeValue($"{DateTimeOffset.UtcNow:O}#rearmed"))
            .Remove("sentAt").Remove("ttl")), Ct);
    }

    private static async Task<int> TenantItemCountAsync(Guid tenant)
    {
        var response = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
        {
            TableName = DynamoDbFixture.Table(MediaTable.Name),
            IndexName = DynamoKeys.TenantIndex,
            KeyConditionExpression = "TENANT_PK = :t",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = new(DynamoKeys.TenantPartition(tenant)) },
            Select = Amazon.DynamoDBv2.Select.COUNT,
        }, Ct);
        return response.Count ?? 0;
    }
}
