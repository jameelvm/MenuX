using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using MenuX.Catalog.Endpoints;
using MenuX.Infrastructure.Messaging;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Media;
using MenuX.IntegrationTests.Worker;
using MenuX.Media.Domain;
using MenuX.Media.Endpoints;

namespace MenuX.IntegrationTests.Catalog;

/// <summary>
/// Item images (FR-CAT-01 + FR-MEDIA-01; week-3 exit criterion "editor creates items with processed
/// images"). Catalog checks the image through <c>IMediaApi</c> when it is attached; Media knows nothing
/// about items, so deleting an image leaves the item unchanged with an unresolved reference (option A,
/// product owner 2026-12-06).
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class CatalogItemImageTests(PostgresFixture db, LocalStackFixture localStack) : IDisposable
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
    public async Task An_uploaded_and_processed_image_is_attached_to_an_item_and_read_back()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var editor = await _api.SignInAsync("item-image-editor");
        var tenant = await editor.CreateTenantAsync();

        // Upload → process.
        var imageId = await UploadAsync(editor, tenant, TestImages.Create(1600, 1000));
        await ProcessAsync(worker);
        var image = await editor.GetJsonAsync<MediaAssetResponse>($"/api/media/{imageId}", tenant);
        Assert.Equal(MediaStatus.Ready, image.Status);
        Assert.Equal([400, 1200], image.Renditions.Select(r => r.Width));

        // Attach → read back.
        var created = await editor.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, CatalogBodies.Item("Burger", imageAssetId: imageId));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var item = (await created.Content.ReadFromJsonAsync<ItemResponse>(Ct))!;
        Assert.Equal(imageId, item.ImageAssetId);
        Assert.Equal(imageId, (await editor.GetJsonAsync<ItemResponse>($"/api/catalog/items/{item.Id}", tenant)).ImageAssetId);

        // Items without an image stay valid, and the image can be removed again.
        var plain = await editor.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, CatalogBodies.Item("Fries"));
        Assert.Null((await plain.Content.ReadFromJsonAsync<ItemResponse>(Ct))!.ImageAssetId);
        var cleared = await editor.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item.Id}", tenant, CatalogBodies.Item("Burger", version: item.Version));
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Null((await cleared.Content.ReadFromJsonAsync<ItemResponse>(Ct))!.ImageAssetId);
    }

    [Fact]
    public async Task Only_this_tenants_successfully_processed_images_can_be_attached()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var editor = await _api.SignInAsync("item-image-checks");
        using var other = await _api.SignInAsync("item-image-other");
        var tenant = await editor.CreateTenantAsync();
        var otherTenant = await other.CreateTenantAsync();

        var otherTenantsImage = await UploadAsync(other, otherTenant, TestImages.Create(600, 400));
        var rejected = await UploadAsync(editor, tenant, "<html>not an image</html>"u8.ToArray(), "image/png");
        await ProcessAsync(worker);
        Assert.Equal(MediaStatus.Ready, (await other.GetJsonAsync<MediaAssetResponse>($"/api/media/{otherTenantsImage}", otherTenant)).Status);
        Assert.Equal(MediaStatus.Rejected, (await editor.GetJsonAsync<MediaAssetResponse>($"/api/media/{rejected}", tenant)).Status);

        var pending = await UploadAsync(editor, tenant, TestImages.Create(600, 400)); // confirmed, not processed yet
        var awaiting = await StartUploadAsync(editor, tenant, "image/jpeg", 100);    // never uploaded

        foreach (var (label, id) in new[]
        {
            ("another tenant's ready image", otherTenantsImage),
            ("rejected", rejected),
            ("pending", pending),
            ("awaiting upload", awaiting),
            ("unknown", Guid.NewGuid()),
            ("empty", Guid.Empty),
        })
        {
            var response = await editor.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, CatalogBodies.Item("Burger", imageAssetId: id));
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{label}: {(int)response.StatusCode}");
            Assert.Contains("imageAssetId", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // The same image once processed is accepted (on replace too).
        await ProcessAsync(worker);
        var item = await editor.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, CatalogBodies.Item("Burger"));
        var version = (await item.Content.ReadFromJsonAsync<ItemResponse>(Ct))!;
        var attached = await editor.SendAsync(HttpMethod.Put, $"/api/catalog/items/{version.Id}", tenant, CatalogBodies.Item("Burger", version: version.Version, imageAssetId: pending));
        Assert.Equal(HttpStatusCode.OK, attached.StatusCode);
    }

    [Fact]
    public async Task Deleting_an_attached_image_leaves_the_item_intact_with_an_unresolved_reference()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var editor = await _api.SignInAsync("item-image-deleted");
        var tenant = await editor.CreateTenantAsync();
        var imageId = await UploadAsync(editor, tenant, TestImages.Create(1300, 900));
        await ProcessAsync(worker);
        var created = await editor.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, CatalogBodies.Item("Burger", imageAssetId: imageId));
        var item = (await created.Content.ReadFromJsonAsync<ItemResponse>(Ct))!;

        Assert.Equal(HttpStatusCode.NoContent, (await editor.SendAsync(HttpMethod.Delete, $"/api/media/{imageId}", tenant)).StatusCode);

        // The item is untouched: same version, same content, still active, still pointing at the image.
        var after = await editor.GetJsonAsync<ItemResponse>($"/api/catalog/items/{item.Id}", tenant);
        Assert.Equal((item.Version, item.Status, imageId), (after.Version, after.Status, after.ImageAssetId));

        // The editor detects the missing image (404 from Media) and shows "image missing".
        Assert.Equal(HttpStatusCode.NotFound, (await editor.SendAsync(HttpMethod.Get, $"/api/media/{imageId}", tenant)).StatusCode);

        // Saving other changes keeps the unresolved reference (unchanged references aren't re-checked) ...
        var renamed = await editor.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item.Id}", tenant,
            CatalogBodies.Item("Cheeseburger", version: after.Version, imageAssetId: imageId));
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var kept = (await renamed.Content.ReadFromJsonAsync<ItemResponse>(Ct))!;
        Assert.Equal(imageId, kept.ImageAssetId);

        // ... and the image can be replaced with a new one.
        var replacement = await UploadAsync(editor, tenant, TestImages.Create(800, 800));
        await ProcessAsync(worker);
        var replaced = await editor.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item.Id}", tenant,
            CatalogBodies.Item("Cheeseburger", version: kept.Version, imageAssetId: replacement));
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal(replacement, (await replaced.Content.ReadFromJsonAsync<ItemResponse>(Ct))!.ImageAssetId);
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private static async Task ProcessAsync(WorkerHarness worker)
    {
        await worker.RelayDynamoAsync();
        await worker.DrainAsync(QueueNames.Media);
    }

    private static async Task<Guid> StartUploadAsync(ApiClient client, Guid tenant, string contentType, long bytes) =>
        (await StartAsync(client, tenant, contentType, bytes)).Asset.Id;

    private static async Task<UploadResponse> StartAsync(ApiClient client, Guid tenant, string contentType, long bytes)
    {
        var response = await client.SendAsync(HttpMethod.Post, "/api/media/uploads", tenant, new { contentType, bytes });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<UploadResponse>(Ct))!;
    }

    /// <summary>Upload and confirm (not processed yet).</summary>
    private async Task<Guid> UploadAsync(ApiClient client, Guid tenant, byte[] file, string contentType = "image/jpeg")
    {
        var upload = await StartAsync(client, tenant, contentType, file.Length);
        using var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        Assert.True((await _s3Http.PutAsync(new Uri(upload.UploadUrl), content, Ct)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(HttpMethod.Post, $"/api/media/{upload.Asset.Id}/complete", tenant)).StatusCode);
        return upload.Asset.Id;
    }
}
