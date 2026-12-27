using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.S3.Model;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Export;
using MenuX.Infrastructure.Messaging;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Media;
using MenuX.IntegrationTests.Publishing;
using MenuX.Tenancy.Endpoints;
using MenuX.Tenancy.Export;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.IntegrationTests.Worker;

/// <summary>
/// Slice 8c (D8-2, D8-3; doc 07 §7.4): the owner's export of a business: complete, only this business, only for its
/// owner (also while suspended), removed after 7 days and with the business. Protected groups 1 and 3 (doc 10 §12.2).
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class TenantExportTests(PostgresFixture db, LocalStackFixture localStack) : IDisposable
{
    private const string Url = "/api/tenant/exports";

    private readonly ApiFactory _api = new(db);
    private readonly HttpClient _http = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Bucket => LocalStackFixture.S3Options.BucketName(TenantExportFiles.Bucket);

    private string Admin => db.AdminConnectionString;

    public void Dispose()
    {
        _api.Dispose();
        _http.Dispose();
    }

    [Fact]
    public async Task The_owner_downloads_everything_of_this_business_and_nothing_of_another()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var w = await Publish.WorldAsync(db, _api);
        var other = await Publish.WorldAsync(db, _api);
        var photo = await Publish.UploadPhotoAsync(worker, w);
        var withPhoto = await w.Owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{w.Item1}", w.Tenant, CatalogBodies.Item("برجر", version: 1, imageAssetId: photo));
        Assert.Equal(HttpStatusCode.OK, withPhoto.StatusCode);
        await w.Owner.CreateModifierGroupAsync(w.Tenant);
        var menu = await Publish.MenuAsync(w, w.Downtown);
        await Publish.RequestAsync(w, menu.Id);
        await Publish.SettleAsync(worker, w.Tenant);
        Assert.Equal("LIVE", (await Publish.PublicationAsync(w, menu.Id)).Status);
        var qr = (await (await w.Owner.SendAsync(HttpMethod.Post, $"/api/locations/{w.Downtown}/qr-codes", w.Tenant, new { name = "Table 1" },
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = "export-qr" })).Content.ReadFromJsonAsync<MenuX.Publishing.Endpoints.QrCodeResponse>(Ct))!.Code;

        foreach (var x in new[] { w, other })
        {
            Assert.Equal(HttpStatusCode.Created, (await x.Owner.SendAsync(HttpMethod.Post, "/api/invitations", x.Tenant,
                new { email = $"waiting-{x.Tenant}@example.test", roleKey = "staff", locationIds = new[] { x.Downtown } })).StatusCode);
        }

        // A second click joins the export that is being prepared.
        var requested = await RequestAsync(w.Owner, w.Tenant);
        Assert.Equal("pending", requested.Status);
        Assert.Equal(requested.Id, (await RequestAsync(w.Owner, w.Tenant)).Id);
        Assert.Equal((HttpStatusCode.Conflict, "export_not_ready"), await RefusedAsync(w.Owner, w.Tenant, HttpMethod.Post, $"{Url}/{requested.Id}/link"));

        await RunAsync(worker, w.Tenant);
        var ready = Assert.Single(await w.Owner.GetJsonAsync<List<TenantExportResponse>>(Url, w.Tenant));
        Assert.Equal(("ready", TimeSpan.FromDays(7)), (ready.Status, ready.ExpiresAt - ready.CompletedAt));

        var link = await LinkAsync(w.Owner, w.Tenant, ready.Id);
        Assert.InRange(link.ExpiresAt - DateTimeOffset.UtcNow, TimeSpan.FromHours(23.9), TimeSpan.FromHours(24));
        using var download = await _http.GetAsync(new Uri(link.Url), Ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Matches("^menux-.+[.]zip$", download.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        var bytes = await download.Content.ReadAsByteArrayAsync(Ct);
        Assert.Equal(ready.SizeBytes, bytes.Length);
        using (var tampered = await _http.GetAsync(new Uri(link.Url.Replace(w.Tenant.ToString(), other.Tenant.ToString(), StringComparison.Ordinal)), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, tampered.StatusCode); // the link is for this one file only
        }

        using var zip = new ZipArchive(new MemoryStream(bytes));
        var files = zip.Entries.ToDictionary(e => e.FullName, Read, StringComparer.Ordinal);
        Assert.Equal(
            new[]
            {
                "README.txt", "catalog.json", "identity.json", "media.json", "menus.json", $"photos/{photo}.jpg",
                $"published-menus/{menu.Id}/1.json", "publishing.json", "tenancy.json",
            }.Order(StringComparer.Ordinal), files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(TestImages.Create(900, 600), files[$"photos/{photo}.jpg"]);
        Assert.Contains("All files are included.", Text("README.txt"), StringComparison.Ordinal);

        var tenancy = Json("tenancy.json");
        Assert.Equal("Test Bistro", tenancy.GetProperty("business").GetProperty("name").GetString());
        Assert.Equal(["airport", "downtown"], Values(tenancy, "locations", "webAddress"));
        var staff = Json("identity.json").GetProperty("staff").EnumerateArray().ToList();
        Assert.Equal(3, staff.Count);
        Assert.All(staff, s => Assert.EndsWith("@example.test", s.GetProperty("email").GetString(), StringComparison.Ordinal));
        Assert.Equal(w.Downtown.ToString(), Assert.Single(staff.SelectMany(s => s.GetProperty("limitedToLocationIds").EnumerateArray())).GetString());
        Assert.Equal([$"waiting-{w.Tenant}@example.test"], Values(Json("identity.json"), "waitingInvitations", "email")); // and nothing of its link
        var item = Json("catalog.json").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == w.Item1.ToString());
        Assert.Equal(("برجر", 1299L, photo.ToString()), (item.GetProperty("name").GetProperty("en-US").GetString(),
            item.GetProperty("price").GetProperty("amount").GetInt64(), item.GetProperty("imageAssetId").GetString()));
        Assert.Contains("برجر", Text("catalog.json"), StringComparison.Ordinal); // readable, not \u escapes
        Assert.Single(Values(Json("catalog.json"), "modifierGroups", "id"));
        var menus = Json("menus.json");
        Assert.Equal([menu.Id.ToString()], Values(menus, "menus", "id"));
        Assert.Equal([menu.Id.ToString(), menu.Id.ToString()], Values(menus, "sections", "menuId"));
        Assert.Equal([w.Item1.ToString()], Values(menus, "placedItems", "itemId"));
        Assert.Equal([photo.ToString()], Values(Json("media.json"), "photos", "assetId"));
        var publishing = Json("publishing.json");
        Assert.Equal([menu.Id.ToString()], Values(publishing, "liveMenus", "menuId"));
        Assert.Equal([menu.Id.ToString()], Values(publishing, "publishedVersions", "menuId"));
        Assert.Equal([qr], Values(publishing, "qrCodes", "code"));

        // Every kind of record is either exported by name or known as internal, and nothing internal or foreign is inside.
        foreach (var name in files.Keys.Where(f => f.EndsWith(".json", StringComparison.Ordinal)))
        {
            Assert.DoesNotContain($"\"{MenuX.Infrastructure.Dynamo.DynamoExportMap.Other}\":", Text(name), StringComparison.Ordinal);
            foreach (var secret in new[] { "TENANT_PK", "GSI1PK", "leaseToken", "idp_subject", "hangeSeq\"", "ublicationRevision", "pointerRevision", "snapshotKey", "sourceKey", other.Tenant.ToString(), other.Item1.ToString(), other.Downtown.ToString() })
            {
                Assert.DoesNotContain(secret, Text(name), StringComparison.Ordinal);
            }
        }

        Assert.Equal("tenant.export_link_created,tenant.export_requested", await Sql.ScalarAsync<string>(Admin,
            "SELECT string_agg(action, ',' ORDER BY action) FROM audit.audit_events WHERE tenant_id = @t AND action LIKE 'tenant.export%'", ("t", w.Tenant)));

        string Text(string name) => System.Text.Encoding.UTF8.GetString(files[name]);
        JsonElement Json(string name) => JsonSerializer.Deserialize<JsonElement>(files[name]);
    }

    [Fact]
    public async Task Every_module_that_stores_data_of_a_business_exports_it()
    {
        using var scope = _api.Services.CreateScope();
        Assert.Empty(scope.ServiceProvider.GetServices<ITenantDataExport>()); // the API can't read a whole business
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var purges = worker.Services.GetServices<ITenantDataPurge>().Select(p => p.ModuleKey).Order(StringComparer.Ordinal);
        var exports = worker.Services.GetServices<ITenantDataExport>().Select(e => e.ModuleKey);
        Assert.Equal(purges, exports.Append("audit").Order(StringComparer.Ordinal)); // the audit log isn't part of the export
    }

    [Theory]
    [InlineData("suspended_at = now()", "suspended")] // product owner, 2026-12-25: a suspended business can export
    [InlineData("deletion_requested_at = now()", "pending_deletion")]
    [InlineData("suspended_at = now(), deletion_requested_at = now()", "pending_deletion")]
    public async Task The_owner_of_a_suspended_or_ending_business_can_export(string change, string status)
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var owner = await _api.SignInAsync("export-owner");
        var tenant = await owner.CreateTenantAsync();
        await Sql.ExecuteAsync(Admin, $"UPDATE tenancy.tenants SET {change} WHERE id = @t", ("t", tenant));
        Assert.Equal(status, await Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenants WHERE id = @t", ("t", tenant)));

        var export = await RequestAsync(owner, tenant);
        await RunAsync(worker, tenant);
        using var download = await _http.GetAsync(new Uri((await LinkAsync(owner, tenant, export.Id)).Url), Ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(status, await Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenants WHERE id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task Only_an_owner_of_the_whole_business_can_export_and_not_once_erasing_has_started()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var w = await Publish.WorldAsync(db, _api);
        var export = await RequestAsync(w.Owner, w.Tenant);
        await RunAsync(worker, w.Tenant);
        using var limitedOwner = await _api.SignInAsync("limited-owner");
        await TestDb.AddMemberAsync(db, w.Tenant, limitedOwner.UserId, Guid.Parse("0193a000-0000-7000-8000-000000000001"), w.Downtown);

        var calls = new[] { (HttpMethod.Post, Url), (HttpMethod.Get, Url), (HttpMethod.Post, $"{Url}/{export.Id}/link") };
        foreach (var (method, url) in calls)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await w.Admin.SendAsync(method, url, w.Tenant)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await limitedOwner.SendAsync(method, url, w.Tenant)).StatusCode);
        }

        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET status = 'deleting' WHERE id = @t", ("t", w.Tenant));
        foreach (var (method, url) in calls)
        {
            Assert.False((await w.Owner.SendAsync(method, url, w.Tenant)).IsSuccessStatusCode);
        }

        Assert.Equal(1, await CountAsync(w.Tenant));
    }

    [Fact]
    public async Task A_failed_export_is_tried_again_and_given_up_after_three_runs()
    {
        var fault = new FaultyExport();
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, s => s.AddSingleton<ITenantDataExport>(fault));
        using var owner = await _api.SignInAsync("export-retry");
        var tenant = await owner.CreateTenantAsync();
        fault.For = tenant;
        fault.Failures = 1;

        var export = await RequestAsync(owner, tenant);
        await RunAsync(worker, tenant);
        Assert.Equal("pending", await StatusAsync(tenant, export.Id));
        await SweepAsync(worker, tenant);
        await RunAsync(worker, tenant);
        Assert.Equal("ready", await StatusAsync(tenant, export.Id));

        fault.Failures = 3;
        var second = await RequestAsync(owner, tenant);
        for (var run = 0; run < 3; run++)
        {
            Assert.Equal("pending", await StatusAsync(tenant, second.Id));
            await RunAsync(worker, tenant);
            await SweepAsync(worker, tenant);
        }

        var shown = await owner.SendAsync(HttpMethod.Get, Url, tenant);
        var text = await shown.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(FaultyExport.Message, text, StringComparison.Ordinal); // no internal errors for the owner
        Assert.Equal(["failed", "ready"], JsonSerializer.Deserialize<JsonElement>(text).EnumerateArray().Select(e => e.GetProperty("status").GetString()));
        Assert.Equal(1, await VersionsAsync(TenantExportFiles.TenantPrefix(tenant))); // a failure leaves the older file alone

        // The owner can ask again.
        var third = await RequestAsync(owner, tenant);
        await RunAsync(worker, tenant);
        Assert.Equal("ready", await StatusAsync(tenant, third.Id));
    }

    [Fact]
    public async Task A_run_that_lost_its_lease_never_replaces_the_result_of_the_next_run()
    {
        var fault = new FaultyExport();
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, s => s.AddSingleton<ITenantDataExport>(fault));
        using var owner = await _api.SignInAsync("export-lease");
        var tenant = await owner.CreateTenantAsync();
        var export = await RequestAsync(owner, tenant);
        fault.For = tenant;
        fault.During = async () =>
        {
            fault.During = null;
            await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenant_exports SET lease_until = now() - interval '1 second' WHERE tenant_id = @t", ("t", tenant));
            await HandleAsync(worker, tenant, export.Id); // another worker takes over and finishes
        };
        await HandleAsync(worker, tenant, export.Id);

        Assert.Equal("ready", await StatusAsync(tenant, export.Id));
        Assert.Equal(1, await VersionsAsync(TenantExportFiles.TenantPrefix(tenant)));
        using var download = await _http.GetAsync(new Uri((await LinkAsync(owner, tenant, export.Id)).Url), Ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);

        // A duplicate or late message does nothing.
        await HandleAsync(worker, tenant, export.Id);
        Assert.Equal(1, await VersionsAsync(TenantExportFiles.TenantPrefix(tenant)));
    }

    [Fact]
    public async Task A_new_export_replaces_the_old_file_and_the_file_ends_after_seven_days()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var owner = await _api.SignInAsync("export-expiry");
        var tenant = await owner.CreateTenantAsync();
        var first = await RequestAsync(owner, tenant);
        await RunAsync(worker, tenant);
        var link = await LinkAsync(owner, tenant, first.Id);
        var second = await RequestAsync(owner, tenant);
        await RunAsync(worker, tenant);

        // For the owner the old one is gone at once, its file with the next sweep; an old link then finds nothing.
        Assert.Equal((HttpStatusCode.Conflict, "export_expired"), await RefusedAsync(owner, tenant, HttpMethod.Post, $"{Url}/{first.Id}/link"));
        await SweepAsync(worker, tenant);
        Assert.Equal(0, await VersionsAsync(TenantExportFiles.ExportPrefix(tenant, first.Id)));
        Assert.Equal(1, await VersionsAsync(TenantExportFiles.ExportPrefix(tenant, second.Id)));
        using (var old = await _http.GetAsync(new Uri(link.Url), Ct))
        {
            Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        }

        // A link never outlives the file.
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenant_exports SET expires_at = now() + interval '1 hour' WHERE id = @id", ("id", second.Id));
        Assert.InRange((await LinkAsync(owner, tenant, second.Id)).ExpiresAt - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(50), TimeSpan.FromHours(1));
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenant_exports SET expires_at = now() WHERE id = @id", ("id", second.Id));
        await SweepAsync(worker, tenant);
        Assert.Equal(0, await VersionsAsync(TenantExportFiles.TenantPrefix(tenant)));
        Assert.Equal("expired", await StatusAsync(tenant, second.Id));
    }

    [Fact]
    public async Task Erasing_the_business_erases_its_exports_even_one_that_is_being_prepared()
    {
        var fault = new FaultyExport();
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, s => s.AddSingleton<ITenantDataExport>(fault));
        using var owner = await _api.SignInAsync("export-erase");
        var (tenant, bystander) = (await owner.CreateTenantAsync(), await owner.CreateTenantAsync());
        foreach (var t in new[] { tenant, bystander })
        {
            await RequestAsync(owner, t);
            await RunAsync(worker, t);
        }

        var late = await RequestAsync(owner, tenant);
        fault.For = tenant;
        fault.During = async () =>
        {
            fault.During = null;
            await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = now() - interval '31 days' WHERE id = @t", ("t", tenant));
            await worker.RunSupervisorAsync(); // erasing starts while the file is being made
        };
        await HandleAsync(worker, tenant, late.Id);
        Assert.Equal(0, await VersionsAsync(TenantExportFiles.ExportPrefix(tenant, late.Id)));
        Assert.NotEqual("ready", await StatusAsync(tenant, late.Id));

        await worker.EraseAsync(tenant);
        Assert.Equal((0, 0), (await VersionsAsync(TenantExportFiles.TenantPrefix(tenant)), await CountAsync(tenant)));
        Assert.Equal((1, 1), (await VersionsAsync(TenantExportFiles.TenantPrefix(bystander)), await CountAsync(bystander)));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>An extra module that fails or runs something in the middle of one business's export.</summary>
    private sealed class FaultyExport : ITenantDataExport
    {
        public const string Message = "secret-internal-detail";

        public Guid For { get; set; }

        public int Failures { get; set; }

        public Func<Task>? During { get; set; }

        public string ModuleKey => "zz-test";

        public async Task ExportAsync(Guid tenantId, TenantExportArchive archive, CancellationToken cancellationToken)
        {
            if (tenantId != For)
            {
                return;
            }

            if (Failures > 0)
            {
                Failures--;
                throw new InvalidOperationException(Message);
            }

            if (During is { } during)
            {
                await during();
            }
        }
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static IEnumerable<string?> Values(JsonElement file, string list, string property) =>
        file.GetProperty(list).EnumerateArray().Select(e => e.GetProperty(property).GetString()).Order(StringComparer.Ordinal);

    private static async Task<TenantExportResponse> RequestAsync(ApiClient owner, Guid tenant)
    {
        var response = await owner.SendAsync(HttpMethod.Post, Url, tenant);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<TenantExportResponse>(Ct))!;
    }

    private static async Task<TenantExportLinkResponse> LinkAsync(ApiClient owner, Guid tenant, Guid export)
    {
        var response = await owner.SendAsync(HttpMethod.Post, $"{Url}/{export}/link", tenant);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<TenantExportLinkResponse>(Ct))!;
    }

    private static async Task<(HttpStatusCode Status, string? Code)> RefusedAsync(ApiClient owner, Guid tenant, HttpMethod method, string url)
    {
        var response = await owner.SendAsync(method, url, tenant);
        return (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
    }

    /// <summary>Sends and handles the tenant's waiting tasks, as the relay and the consumer do in the background.</summary>
    private static async Task RunAsync(WorkerHarness worker, Guid tenant)
    {
        await worker.RelayUntilSentAsync(tenant);
        await worker.DrainAsync(QueueNames.Tenancy);
    }

    private static async Task HandleAsync(WorkerHarness worker, Guid tenant, Guid export)
    {
        await using var scope = worker.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantExportHandler>().HandleAsync(
            new InboundMessage(Guid.NewGuid(), QueueNames.Tenancy, TenantExportFiles.MessageType, tenant, $"{{\"exportId\":\"{export}\"}}", 1), Ct);
    }

    /// <summary>One sweep after the waiting time of this tenant's exports has passed.</summary>
    private async Task SweepAsync(WorkerHarness worker, Guid tenant)
    {
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenant_exports SET next_attempt_at = now() WHERE tenant_id = @t AND next_attempt_at IS NOT NULL", ("t", tenant));
        await worker.Services.GetRequiredService<TenantExportSweep>().RunOnceAsync(Ct);
    }

    private Task<string> StatusAsync(Guid tenant, Guid export) =>
        Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenant_exports WHERE tenant_id = @t AND id = @id", ("t", tenant), ("id", export));

    private Task<int> CountAsync(Guid tenant) => Sql.ScalarAsync<int>(Admin, "SELECT count(*) FROM tenancy.tenant_exports WHERE tenant_id = @t", ("t", tenant));

    private async Task<int> VersionsAsync(string prefix) =>
        (await localStack.S3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, Prefix = prefix }, Ct)).Versions?.Count ?? 0;
}
