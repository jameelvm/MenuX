using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MenuX.Catalog.Endpoints;

namespace MenuX.IntegrationTests.Api;

/// <summary>
/// Week 3 slice 2: the catalog API through the real host (PostgreSQL for tenancy/identity/audit, DynamoDB
/// Local for the catalog). Covers FR-CAT-01…09, market packs (ADR-19), multilingual content (P14/U5), the
/// price object (U10), F6 name sorting and optimistic concurrency (409 version_conflict, T9 proposed).
/// </summary>
public sealed class CatalogApiTests(PostgresFixture db) : IDisposable
{
    private readonly ApiFactory _api = new(db);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Item_lifecycle_versions_every_change_and_rejects_stale_saves()
    {
        using var owner = await _api.SignInAsync("owner");
        var tenant = await owner.CreateTenantAsync();
        var itemId = await owner.CreateCatalogItemAsync(tenant, name: "Burger");

        var created = await owner.GetJsonAsync<ItemResponse>($"/api/catalog/items/{itemId}", tenant);
        Assert.Equal((1L, "active", 1299L, "USD"), (created.Version, created.Status, created.Price!.Amount, created.Price.Currency));
        Assert.Equal(["milk", "wheat"], created.Allergens);
        Assert.Equal(owner.UserId, created.UpdatedBy);

        var updated = await owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{itemId}", tenant, CatalogBodies.Item("Cheeseburger", version: 1, amount: 1499));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var v2 = (await updated.Content.ReadFromJsonAsync<ItemResponse>(Ct))!;
        Assert.Equal((2L, "Cheeseburger", 1499L), (v2.Version, v2.Name["en-US"], v2.Price!.Amount));

        // A second editor still holding version 1 can't overwrite the change.
        var stale = await owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{itemId}", tenant, CatalogBodies.Item("Old name", version: 1));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var problem = await stale.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(CatalogEndpoints.VersionConflictCode, problem.GetProperty("code").GetString());
        Assert.Equal(2, problem.GetProperty("currentVersion").GetInt64());
        Assert.Equal("Cheeseburger", (await owner.GetJsonAsync<ItemResponse>($"/api/catalog/items/{itemId}", tenant)).Name["en-US"]);

        // Archive moves the item to the archived list; restore brings it back.
        var archived = await owner.SendAsync(HttpMethod.Post, $"/api/catalog/items/{itemId}/archive", tenant, new { version = 2 });
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        Assert.DoesNotContain((await ListAsync(owner, tenant, "active")).Items, i => i.Id == itemId);
        var archivedItem = Assert.Single((await ListAsync(owner, tenant, "archived")).Items, i => i.Id == itemId);
        Assert.Equal((3L, "archived"), (archivedItem.Version, archivedItem.Status));

        Assert.Equal(HttpStatusCode.Conflict, (await owner.SendAsync(HttpMethod.Post, $"/api/catalog/items/{itemId}/restore", tenant, new { version = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Post, $"/api/catalog/items/{itemId}/restore", tenant, new { version = 3 })).StatusCode);
        Assert.Contains((await ListAsync(owner, tenant, "active")).Items, i => i.Id == itemId && i.Version == 4);

        var audit = await owner.GetJsonAsync<List<MenuX.Audit.Endpoints.AuditEndpoints.AuditEventResponse>>("/api/audit", tenant);
        foreach (var action in new[] { "catalog.item.created", "catalog.item.updated", "catalog.item.archived", "catalog.item.restored" })
        {
            Assert.Contains(audit, e => e.Action == action && e.ActorId == owner.UserId);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await owner.SendAsync(HttpMethod.Get, $"/api/catalog/items/{Guid.CreateVersion7()}", tenant)).StatusCode);
    }

    [Fact]
    public async Task Invalid_items_are_rejected_with_field_errors()
    {
        using var owner = await _api.SignInAsync("owner");
        var tenant = await owner.CreateTenantAsync();
        var itemId = await owner.CreateCatalogItemAsync(tenant);

        var cases = new (object Body, string Field)[]
        {
            (new { name = new Dictionary<string, string> { ["en"] = "No default" }, price = new { amount = 100 } }, "name"),
            (new { name = new Dictionary<string, string> { ["en-US"] = "X", ["fr"] = "Y" }, price = new { amount = 100 } }, "name"),
            (new { name = new Dictionary<string, string> { ["en-US"] = "X" }, price = new { amount = 100, currency = "EUR" } }, "price"),
            (new { name = new Dictionary<string, string> { ["en-US"] = "X" }, price = new { amount = -1 } }, "price"),
            (new { name = new Dictionary<string, string> { ["en-US"] = "X" } }, "price"),
            (new { name = new Dictionary<string, string> { ["en-US"] = "X" }, price = new { amount = 100 }, allergens = new[] { "gluten" } }, "allergens"),
            (new { name = new Dictionary<string, string> { ["en-US"] = "X" }, price = new { amount = 100 }, dietary = new[] { "keto" } }, "dietary"),
            (new { name = new Dictionary<string, string> { ["en-US"] = "X" }, price = new { amount = 100 }, halalStatus = "maybe" }, "halalStatus"),
            (new { name = new Dictionary<string, string> { ["en-US"] = "X" }, price = new { amount = 100 }, calories = 20000 }, "calories"),
            (new { name = new Dictionary<string, string> { ["en-US"] = "X" }, price = new { amount = 100 }, modifierGroupIds = new[] { Guid.CreateVersion7() } }, "modifierGroupIds"),
            (new { name = new Dictionary<string, string> { ["en-US"] = "X" }, variants = new[] { new { name = new Dictionary<string, string> { ["en-US"] = "Small" } } } }, "variants[0].price"),
        };
        foreach (var (body, field) in cases)
        {
            var response = await owner.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
            Assert.True(errors.TryGetProperty(field, out _), $"expected an error for {field}: {errors}");
        }

        // A replace without the loaded version is rejected (T9: every edit carries its version).
        var noVersion = await owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{itemId}", tenant, CatalogBodies.Item("X"));
        Assert.Equal(HttpStatusCode.BadRequest, noVersion.StatusCode);
        Assert.True((await noVersion.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("version", out _));
    }

    [Fact]
    public async Task Variants_carry_their_own_prices_and_keep_their_ids_across_saves()
    {
        using var owner = await _api.SignInAsync("owner");
        var tenant = await owner.CreateTenantAsync();
        var body = new
        {
            name = new Dictionary<string, string> { ["en-US"] = "Latte" },
            variants = new[]
            {
                new { name = new Dictionary<string, string> { ["en-US"] = "Small" }, price = new { amount = 350L }, calories = (int?)120 },
                new { name = new Dictionary<string, string> { ["en-US"] = "Large" }, price = new { amount = 450L }, calories = (int?)null },
            },
            dietary = new[] { "vegetarian" },
            containsAlcohol = false,
        };
        var created = await owner.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, body);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var item = (await created.Content.ReadFromJsonAsync<ItemResponse>(Ct))!;
        Assert.Null(item.Price);
        Assert.Equal([350L, 450L], item.Variants.Select(v => v.Price.Amount));
        Assert.Equal(120, item.Variants[0].Calories);
        Assert.False(item.ContainsAlcohol);

        var small = item.Variants[0];
        var replaced = await owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item.Id}", tenant, new
        {
            name = new Dictionary<string, string> { ["en-US"] = "Latte" },
            variants = new[] { new { id = small.Id, name = new Dictionary<string, string> { ["en-US"] = "Small" }, price = new { amount = 375L } } },
            version = 1,
        });
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        var after = (await replaced.Content.ReadFromJsonAsync<ItemResponse>(Ct))!;
        var variant = Assert.Single(after.Variants);
        Assert.Equal((small.Id, 375L), (variant.Id, variant.Price.Amount));
        Assert.Null(after.ContainsAlcohol); // a replace sends the whole content
    }

    [Fact]
    public async Task Items_are_listed_by_normalized_name_in_pages_and_cursors_are_checked()
    {
        using var owner = await _api.SignInAsync("owner");
        using var other = await _api.SignInAsync("other");
        var tenant = await owner.CreateTenantAsync();
        var otherTenant = await other.CreateTenantAsync();
        foreach (var name in new[] { "cherry pie", "Banana split", "Äpfel", "apple tart", "  Éclair " })
        {
            await owner.CreateCatalogItemAsync(tenant, name: name);
        }

        await other.CreateCatalogItemAsync(otherTenant, name: "Aardvark");
        await other.CreateCatalogItemAsync(otherTenant, name: "Zucchini");

        var first = await ListAsync(owner, tenant, "active", limit: 2);
        Assert.Equal(["Äpfel", "apple tart"], first.Items.Select(i => i.Name["en-US"]));
        Assert.NotNull(first.NextCursor);

        var rest = await ListAsync(owner, tenant, "active", limit: 10, cursor: first.NextCursor);
        Assert.Equal(["Banana split", "cherry pie", "Éclair"], rest.Items.Select(i => i.Name["en-US"]));

        // A tampered cursor, or another tenant's cursor, is rejected instead of moving the start position.
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.SendAsync(HttpMethod.Get, "/api/catalog/items?cursor=not-a-cursor", tenant)).StatusCode);
        var foreign = await ListAsync(other, otherTenant, "active", limit: 1);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await owner.SendAsync(HttpMethod.Get, $"/api/catalog/items?cursor={foreign.NextCursor}", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await owner.SendAsync(HttpMethod.Get, $"/api/catalog/items?status=archived&cursor={first.NextCursor}", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.SendAsync(HttpMethod.Get, "/api/catalog/items?limit=500", tenant)).StatusCode);
    }

    [Fact]
    public async Task UAE_tenant_gets_its_market_pack_Arabic_names_and_AED()
    {
        using var owner = await _api.SignInAsync("owner");
        var response = await owner.SendAsync(HttpMethod.Post, "/api/tenants", body: new
        {
            slug = $"ae-{Guid.NewGuid():N}"[..20],
            displayName = "مطعم",
            businessType = "restaurant",
            countryCode = "AE",
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var tenant = (await response.Content.ReadFromJsonAsync<ApiClient.IdResponse>(Ct))!.Id;

        var settings = await owner.GetJsonAsync<CatalogSettingsResponse>("/api/catalog/settings", tenant);
        Assert.Equal(("ae", "AED", 2, "ar-AE"), (settings.MarketPack, settings.Currency, settings.CurrencyMinorUnits, settings.DefaultLanguage));
        Assert.Equal(["ar-AE", "en"], settings.SupportedLanguages);
        Assert.Equal("gso-codex-draft", settings.AllergenScheme.Key);
        Assert.Contains("sulphites", settings.AllergenScheme.Codes);
        Assert.NotEmpty(settings.ToVerify);

        // Hamza on alef and ta marbuta don't change the sort order (F6): "أرز" sorts with "ارز".
        foreach (var (ar, en) in new[] { ("شاورما", "Shawarma"), ("أرز بالحليب", "Rice pudding"), ("بقلاوة", "Baklava") })
        {
            var created = await owner.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, new
            {
                name = new Dictionary<string, string> { ["ar-AE"] = ar, ["en"] = en },
                price = new { amount = 2500L },
                halalStatus = "halal",
                containsPork = false,
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var items = (await ListAsync(owner, tenant, "active")).Items;
        Assert.Equal(["أرز بالحليب", "بقلاوة", "شاورما"], items.Select(i => i.Name["ar-AE"]));
        Assert.All(items, i => Assert.Equal(("AED", "halal", false), (i.Price!.Currency, i.HalalStatus!, i.ContainsPork!.Value)));

        // English alone is not enough: the default language (ar-AE) is required.
        var englishOnly = await owner.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, new
        {
            name = new Dictionary<string, string> { ["en"] = "Falafel" },
            price = new { amount = 1500L },
        });
        Assert.Equal(HttpStatusCode.BadRequest, englishOnly.StatusCode);
    }

    [Fact]
    public async Task Modifier_groups_are_validated_versioned_and_referenced_by_items()
    {
        using var owner = await _api.SignInAsync("owner");
        var tenant = await owner.CreateTenantAsync();
        var groupId = await owner.CreateModifierGroupAsync(tenant, "Sauce");
        await owner.CreateModifierGroupAsync(tenant, "Extras");

        var listed = await owner.GetJsonAsync<List<ModifierGroupResponse>>("/api/catalog/modifier-groups", tenant);
        Assert.Equal(["Extras", "Sauce"], listed.Select(g => g.Name["en-US"]));
        var sauce = listed.Single(g => g.Id == groupId);
        Assert.Equal([0L, 75L], sauce.Options.Select(o => o.PriceDelta.Amount));

        var invalid = await owner.SendAsync(HttpMethod.Post, "/api/catalog/modifier-groups", tenant, new
        {
            name = new Dictionary<string, string> { ["en-US"] = "Pick three" },
            options = new[] { new { name = new Dictionary<string, string> { ["en-US"] = "One" } } },
            minSelections = 3,
            maxSelections = 3,
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var replaced = await owner.SendAsync(HttpMethod.Put, $"/api/catalog/modifier-groups/{groupId}", tenant, CatalogBodies.Group("Sauces", version: 1));
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await owner.SendAsync(HttpMethod.Put, $"/api/catalog/modifier-groups/{groupId}", tenant, CatalogBodies.Group("Again", version: 1))).StatusCode);

        var itemId = await owner.CreateCatalogItemAsync(tenant, groupId);
        Assert.Equal([groupId], (await owner.GetJsonAsync<ItemResponse>($"/api/catalog/items/{itemId}", tenant)).ModifierGroupIds);

        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Post, $"/api/catalog/modifier-groups/{groupId}/archive", tenant, new { version = 2 })).StatusCode);
        Assert.DoesNotContain(await owner.GetJsonAsync<List<ModifierGroupResponse>>("/api/catalog/modifier-groups", tenant), g => g.Id == groupId);
        Assert.Contains(await owner.GetJsonAsync<List<ModifierGroupResponse>>("/api/catalog/modifier-groups?status=archived", tenant), g => g.Id == groupId);

        // The item keeps its existing reference to the archived group when edited.
        Assert.Equal(HttpStatusCode.OK,
            (await owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{itemId}", tenant, CatalogBodies.Item("Fries", version: 1, groupId: groupId))).StatusCode);
    }

    [Fact]
    public async Task Members_without_catalog_edit_can_read_but_not_change_the_catalog()
    {
        using var owner = await _api.SignInAsync("owner");
        using var staff = await _api.SignInAsync("staff");
        var tenant = await owner.CreateTenantAsync();
        var itemId = await owner.CreateCatalogItemAsync(tenant);
        await TestDb.AddMemberAsync(db, tenant, staff.UserId, TestDb.StaffRole);

        Assert.Equal(HttpStatusCode.OK, (await staff.SendAsync(HttpMethod.Get, $"/api/catalog/items/{itemId}", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await staff.SendAsync(HttpMethod.Get, "/api/catalog/settings", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, CatalogBodies.Item("X"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await staff.SendAsync(HttpMethod.Post, $"/api/catalog/items/{itemId}/archive", tenant, new { version = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.SendAsync(HttpMethod.Post, "/api/catalog/modifier-groups", tenant, CatalogBodies.Group("X"))).StatusCode);
    }

    private static async Task<ItemPageResponse> ListAsync(ApiClient client, Guid tenant, string status, int limit = 50, string? cursor = null) =>
        await client.GetJsonAsync<ItemPageResponse>(
            $"/api/catalog/items?status={status}&limit={limit}{(cursor is null ? string.Empty : "&cursor=" + cursor)}", tenant);
}
