using System.Net.Http.Json;
using System.Net;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.IntegrationTests.Api;

/// <summary>
/// Protected test group 1 (doc 10 §12.2; doc 09 §4 layer L6): cross-tenant isolation for EVERY /api
/// endpoint, discovered from the running app, so new endpoints can't be forgotten.
///   1. A user of tenant B who selects tenant A gets 404 everywhere (existence not revealed).
///   2. A user working in tenant B who passes tenant A's resource IDs gets 404.
/// Endpoints with a route parameter that has no sample below fail the test until a case is added.
/// </summary>
public sealed class CrossTenantHarnessTests(PostgresFixture db) : IDisposable
{
    /// <summary>Endpoints that work without a selected tenant (the user's own data).</summary>
    private static readonly HashSet<string> TenantFree = new(StringComparer.Ordinal)
    {
        "GET /api/me", "GET /api/me/tenants", "POST /api/tenants",
        "POST /api/invitations/view", "POST /api/invitations/accept", // by secret code, for the invited person only (InvitationTests)
        "GET /api/me/invitations", "POST /api/me/invitations/{invitationId:guid}/accept", // by the person's own verified email (InvitationTests)
    };

    private static readonly Dictionary<string, string> HijackedName = new() { ["en-US"] = "Hijacked" };

    private readonly ApiFactory _api = new(db);

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Every_endpoint_isolates_tenants()
    {
        using var ownerA = await _api.SignInAsync("ownerA");
        using var ownerB = await _api.SignInAsync("ownerB");
        var tenantA = await ownerA.CreateTenantAsync();
        var tenantB = await ownerB.CreateTenantAsync();
        var locationA = await ownerA.CreateLocationAsync(tenantA);
        await ownerB.CreateLocationAsync(tenantB);
        var membershipA = await TestDb.MembershipIdAsync(db, tenantA, ownerA.UserId);
        var groupA = await ownerA.CreateModifierGroupAsync(tenantA);
        var itemA = await ownerA.CreateCatalogItemAsync(tenantA, groupA);
        var assetA = (await (await ownerA.SendAsync(HttpMethod.Post, "/api/media/uploads", tenantA, new { contentType = "image/png", bytes = 10 }))
            .Content.ReadFromJsonAsync<MenuX.Media.Endpoints.UploadResponse>(TestContext.Current.CancellationToken))!.Asset.Id;
        var menuA = (await (await ownerA.SendAsync(HttpMethod.Post, "/api/menus", tenantA, new { name = new Dictionary<string, string> { ["en-US"] = "Lunch" } }))
            .Content.ReadFromJsonAsync<MenuX.Menus.Endpoints.MenuDraftResponse>(TestContext.Current.CancellationToken))!.Id;
        var draftA = await (await ownerA.SendAsync(HttpMethod.Post, $"/api/menus/{menuA}/sections", tenantA,
            new { name = new Dictionary<string, string> { ["en-US"] = "Mains" }, draftVersion = 1 })).Content.ReadFromJsonAsync<MenuX.Menus.Endpoints.MenuDraftResponse>(TestContext.Current.CancellationToken);
        var sectionA = draftA!.Sections[0].Id;
        Assert.Equal(HttpStatusCode.OK, (await ownerA.SendAsync(HttpMethod.Post, $"/api/menus/{menuA}/sections/{sectionA}/items", tenantA, new { itemId = itemA, draftVersion = 2 })).StatusCode);

        var jobA = (await (await ownerA.SendAsync(HttpMethod.Post, $"/api/menus/{menuA}/publish", tenantA, new { expectedDraftVersion = 3 },
                headers: new Dictionary<string, string> { ["Idempotency-Key"] = "harness-job-a" }))
            .Content.ReadFromJsonAsync<MenuX.Publishing.Endpoints.PublishJobResponse>(TestContext.Current.CancellationToken))!.JobId;

        var codeA = (await (await ownerA.SendAsync(HttpMethod.Post, $"/api/locations/{locationA}/qr-codes", tenantA, new { name = "Table 1" },
                headers: new Dictionary<string, string> { ["Idempotency-Key"] = "harness-qr-a" }))
            .Content.ReadFromJsonAsync<MenuX.Publishing.Endpoints.QrCodeResponse>(TestContext.Current.CancellationToken))!.Code;

        var exportA = (await (await ownerA.SendAsync(HttpMethod.Post, "/api/tenant/exports", tenantA))
            .Content.ReadFromJsonAsync<MenuX.Tenancy.Endpoints.TenantExportResponse>(TestContext.Current.CancellationToken))!.Id;

        var invitationA = (await (await ownerA.SendAsync(HttpMethod.Post, "/api/invitations", tenantA, new { email = "waiting@example.test", roleKey = "editor" }))
            .Content.ReadFromJsonAsync<MenuX.Identity.Endpoints.InvitationResponse>(TestContext.Current.CancellationToken))!.Id;

        // Tenant A's resources, by route parameter name.
        var samples = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["code"] = codeA,
            ["businessId"] = tenantA, // Super Admin addresses: 404 for every owner
            ["locationId"] = locationA,
            ["membershipId"] = membershipA,
            ["itemId"] = itemA,
            ["groupId"] = groupA,
            ["assetId"] = assetA,
            ["menuId"] = menuA,
            ["sectionId"] = sectionA,
            ["jobId"] = jobA,
            ["exportId"] = exportA,
            ["invitationId"] = invitationA,
        };

        // Minimal valid bodies, so a 404 can't be masked by a 400.
        var bodies = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["PUT /api/tenant"] = new { displayName = "Hijacked" },
            ["PUT /api/tenant/deletion"] = new { businessName = "Test Bistro" },
            ["POST /api/locations"] = new { slug = "x-loc", name = "X", timezone = "America/New_York" },
            ["PUT /api/locations/{locationId:guid}"] = new { name = "Hijacked" },
            ["PUT /api/members/{membershipId:guid}/roles"] = new { roleKeys = new[] { "editor" } },
            ["POST /api/invitations"] = new { email = "hijacked@example.test", roleKey = "editor" },
            ["POST /api/catalog/items"] = CatalogBodies.Item("Hijacked"),
            ["PUT /api/catalog/items/{itemId:guid}"] = CatalogBodies.Item("Hijacked", version: 1),
            ["POST /api/catalog/items/{itemId:guid}/archive"] = new { version = 1 },
            ["POST /api/catalog/items/{itemId:guid}/restore"] = new { version = 1 },
            ["POST /api/catalog/modifier-groups"] = CatalogBodies.Group("Hijacked"),
            ["PUT /api/catalog/modifier-groups/{groupId:guid}"] = CatalogBodies.Group("Hijacked", version: 1),
            ["POST /api/catalog/modifier-groups/{groupId:guid}/archive"] = new { version = 1 },
            ["POST /api/catalog/modifier-groups/{groupId:guid}/restore"] = new { version = 1 },
            ["POST /api/media/uploads"] = new { contentType = "image/png", bytes = 10 },
            ["POST /api/menus/"] = new { name = HijackedName },
            ["PUT /api/menus/{menuId:guid}"] = new { name = HijackedName, draftVersion = 3 },
            ["PUT /api/menus/{menuId:guid}/locations"] = new { locationIds = Array.Empty<Guid>(), draftVersion = 3 },
            ["PUT /api/menus/{menuId:guid}/schedule"] = new { schedule = (object?)null, draftVersion = 3 },
            ["PUT /api/menus/{menuId:guid}/design"] = new { design = new { template = "classic-heritage" }, draftVersion = 3 },
            ["POST /api/menus/{menuId:guid}/archive"] = new { draftVersion = 3 },
            ["POST /api/menus/{menuId:guid}/restore"] = new { draftVersion = 3 },
            ["POST /api/menus/{menuId:guid}/sections"] = new { name = HijackedName, draftVersion = 3 },
            ["PUT /api/menus/{menuId:guid}/sections/{sectionId:guid}"] = new { name = HijackedName, draftVersion = 3 },
            ["POST /api/menus/{menuId:guid}/sections/{sectionId:guid}/move"] = new { draftVersion = 3 },
            ["POST /api/menus/{menuId:guid}/sections/{sectionId:guid}/items"] = new { itemId = itemA, draftVersion = 3 },
            ["PUT /api/menus/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}"] = new { hidden = true, draftVersion = 3 },
            ["POST /api/menus/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}/move"] = new { draftVersion = 3 },
            ["PUT /api/menus/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}/sold-out"] = new { soldOut = true, draftVersion = 3 },
            ["POST /api/menus/{menuId:guid}/publish"] = new { expectedDraftVersion = 3 },
            ["POST /api/menus/{menuId:guid}/rollback"] = new { publishNumber = 1, expectedPointerRevision = 1 },
            ["POST /api/menus/{menuId:guid}/unpublish"] = new { expectedPointerRevision = 1 },
            ["POST /api/locations/{locationId:guid}/qr-codes"] = new { name = "Hijacked" },
        };

        // Required headers, for the same reason (a missing Idempotency-Key is 400 before 404 by D5-18).
        var headers = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            ["POST /api/menus/{menuId:guid}/publish"] = new Dictionary<string, string> { ["Idempotency-Key"] = "harness-outsider" },
            ["POST /api/menus/{menuId:guid}/rollback"] = new Dictionary<string, string> { ["Idempotency-Key"] = "harness-outsider" },
            ["POST /api/menus/{menuId:guid}/unpublish"] = new Dictionary<string, string> { ["Idempotency-Key"] = "harness-outsider" },
            ["POST /api/locations/{locationId:guid}/qr-codes"] = new Dictionary<string, string> { ["Idempotency-Key"] = "harness-outsider" },
        };

        var endpoints = _api.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api", StringComparison.Ordinal) == true)
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                .Select(method => (Method: method, Route: e.RoutePattern.RawText!, Parameters: e.RoutePattern.Parameters.Select(p => p.Name).ToList())))
            .ToList();
        Assert.NotEmpty(endpoints);

        var failures = new List<string>();
        foreach (var (method, route, parameters) in endpoints)
        {
            var key = $"{method} {route}";
            if (TenantFree.Contains(key))
            {
                continue;
            }

            var missing = parameters.Where(p => !samples.ContainsKey(p)).ToList();
            if (missing.Count > 0)
            {
                failures.Add($"{key}: no cross-tenant sample for {string.Join(", ", missing)} (add one to this test)");
                continue;
            }

            var url = parameters.Aggregate(route, (u, p) => System.Text.RegularExpressions.Regex.Replace(u, "[{]" + p + "(:[^}]*)?[}]", samples[p].ToString()!));
            bodies.TryGetValue(key, out var body);
            headers.TryGetValue(key, out var header);

            // 1. Outsider selects tenant A.
            var asOutsider = await ownerB.SendAsync(new HttpMethod(method), url, tenantA, body, headers: header);
            if (asOutsider.StatusCode != HttpStatusCode.NotFound)
            {
                failures.Add($"{key} with X-Tenant-Id of another tenant: {(int)asOutsider.StatusCode} (expected 404)");
            }

            // 2. Own tenant B, tenant A's IDs.
            if (parameters.Count > 0)
            {
                var withForeignIds = await ownerB.SendAsync(new HttpMethod(method), url, tenantB, body, headers: header);
                if (withForeignIds.StatusCode != HttpStatusCode.NotFound)
                {
                    failures.Add($"{key} with another tenant's IDs: {(int)withForeignIds.StatusCode} (expected 404)");
                }
            }
        }

        Assert.True(failures.Count == 0, "Cross-tenant failures:\n" + string.Join('\n', failures));

        // Tenant A is unchanged.
        Assert.Equal(MenuX.Media.Domain.MediaStatus.AwaitingUpload,
            (await ownerA.GetJsonAsync<MenuX.Media.Endpoints.MediaAssetResponse>($"/api/media/{assetA}", tenantA)).Status);
        var tenant = await ownerA.GetJsonAsync<MenuX.Tenancy.Endpoints.TenancyEndpoints.TenantResponse>("/api/tenant", tenantA);
        Assert.Equal("Test Bistro", tenant.DisplayName);
        var item = await ownerA.GetJsonAsync<MenuX.Catalog.Endpoints.ItemResponse>($"/api/catalog/items/{itemA}", tenantA);
        Assert.Equal(("Burger", 1L, "active"), (item.Name["en-US"], item.Version, item.Status));
        var group = await ownerA.GetJsonAsync<MenuX.Catalog.Endpoints.ModifierGroupResponse>($"/api/catalog/modifier-groups/{groupA}", tenantA);
        Assert.Equal(("Sauce", 1L, "active"), (group.Name["en-US"], group.Version, group.Status));
        var menu = await ownerA.GetJsonAsync<MenuX.Menus.Endpoints.MenuDraftResponse>($"/api/menus/{menuA}", tenantA);
        var codes = await ownerA.GetJsonAsync<MenuX.Publishing.Endpoints.QrCodeListResponse>($"/api/locations/{locationA}/qr-codes", tenantA);
        Assert.Equal([(codeA, "ACTIVE", "Table 1")], codes.Codes.Select(c => (c.Code, c.Status, c.Name))); // not revoked, renamed or added to
        Assert.Equal(("Lunch", 3L, "draft", 1), (menu.Name["en-US"], menu.DraftVersion, menu.Status, menu.Sections[0].Items.Count));
    }
}
