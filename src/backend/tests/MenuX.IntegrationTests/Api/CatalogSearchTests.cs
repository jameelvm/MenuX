using System.Net;
using System.Net.Http.Json;
using MenuX.Catalog.Application;
using MenuX.Catalog.Endpoints;
using MenuX.Infrastructure.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.IntegrationTests.Api;

/// <summary>
/// Catalog search (doc 07 C9, product owner 2026-12-08): <c>q</c> on <c>GET /api/catalog/items</c> matches the
/// F6-normalized name in every language over the whole tenant catalog, on the same tenant-scoped GSI1 Query
/// (no Scan, no index, no search service). The cursor is the last examined item and is bound to the tenant,
/// status and normalized text; each request examines at most 1,000 items.
/// </summary>
public sealed class CatalogSearchTests(PostgresFixture db) : IDisposable
{
    private readonly ApiFactory _api = new(db);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Search_finds_items_beyond_the_first_page_of_the_catalog()
    {
        using var owner = await _api.SignInAsync("owner");
        var tenant = await owner.CreateTenantAsync();
        for (var i = 1; i <= 55; i++)
        {
            await owner.CreateCatalogItemAsync(tenant, name: $"Item {i:D3}");
        }

        await owner.CreateCatalogItemAsync(tenant, name: "Zesty wrap");

        // Without search, the first page (50) doesn't reach it.
        var firstPage = await ListAsync(owner, tenant);
        Assert.Equal(50, firstPage.Items.Count);
        Assert.DoesNotContain(firstPage.Items, i => i.Name["en-US"] == "Zesty wrap");

        var found = await ListAsync(owner, tenant, q: "zesty");
        Assert.Equal("Zesty wrap", Assert.Single(found.Items).Name["en-US"]);
        Assert.Null(found.NextCursor);

        // Matches anywhere in the name, case and spacing ignored.
        var middle = await ListAsync(owner, tenant, q: "  WRAP ");
        Assert.Equal("Zesty wrap", Assert.Single(middle.Items).Name["en-US"]);
    }

    [Fact]
    public async Task Search_pages_in_name_order_without_duplicates_or_gaps()
    {
        using var owner = await _api.SignInAsync("owner");
        var tenant = await owner.CreateTenantAsync();
        foreach (var name in new[] { "Fries", "Cheeseburger", "Burger deluxe", "Salad", "Veggie burger", "Burger", "Shake", "Chicken burger" })
        {
            await owner.CreateCatalogItemAsync(tenant, name: name);
        }

        var seen = new List<string>();
        string? cursor = null;
        var calls = 0;
        do
        {
            var page = await ListAsync(owner, tenant, q: "burger", limit: 2, cursor: cursor);
            Assert.True(page.Items.Count <= 2);
            seen.AddRange(page.Items.Select(i => i.Name["en-US"]));
            cursor = page.NextCursor;
            Assert.True(++calls < 10);
        }
        while (cursor is not null);

        // Same order as the plain list (GSI1 sort key): a space sorts before the "#" delimiter, so "Burger deluxe"
        // comes before "Burger".
        Assert.Equal(["Burger deluxe", "Burger", "Cheeseburger", "Chicken burger", "Veggie burger"], seen);
        var listed = (await ListAsync(owner, tenant)).Items.Select(i => i.Name["en-US"]).Where(n => n.Contains("urger", StringComparison.Ordinal));
        Assert.Equal(listed, seen);

        // Archived items are searched only in the archived list.
        var fries = (await ListAsync(owner, tenant, q: "fries")).Items.Single();
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Post, $"/api/catalog/items/{fries.Id}/archive", tenant, new { version = fries.Version })).StatusCode);
        Assert.Empty((await ListAsync(owner, tenant, q: "fries")).Items);
        Assert.Single((await ListAsync(owner, tenant, "archived", q: "fries")).Items);
    }

    [Fact]
    public async Task Search_matches_Arabic_variants_and_every_language()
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
        foreach (var (ar, en) in new[] { ("شاورما دجاج", "Chicken shawarma"), ("أرز بالحليب", "Rice pudding"), ("بقلاوة", "Baklava"), ("عصير", "Juice") })
        {
            var created = await owner.SendAsync(HttpMethod.Post, "/api/catalog/items", tenant, new
            {
                name = new Dictionary<string, string> { ["ar-AE"] = ar, ["en"] = en },
                price = new { amount = 2500L },
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        async Task<string[]> Names(string q) => [.. (await ListAsync(owner, tenant, q: q)).Items.Select(i => i.Name["en"])];

        Assert.Equal(["Rice pudding"], await Names("ارز"));       // alef without hamza finds أرز
        Assert.Equal(["Rice pudding"], await Names("إرز"));       // hamza below too
        Assert.Equal(["Baklava"], await Names("بقلاوه"));          // heh finds ta marbuta
        Assert.Equal(["Chicken shawarma"], await Names("شـاورما")); // tatweel ignored
        Assert.Equal(["Chicken shawarma"], await Names("شَاوَرْمَا")); // harakat ignored
        Assert.Equal(["Rice pudding"], await Names("حليب"));      // part of a word
        Assert.Equal(["Rice pudding"], await Names("PUDDING"));   // the English name of the same item
        Assert.Equal(["Chicken shawarma"], await Names("chicken"));
        Assert.Empty(await Names("pizza"));
    }

    [Fact]
    public async Task Search_cursors_are_bound_to_tenant_status_and_normalized_text()
    {
        using var owner = await _api.SignInAsync("owner");
        using var other = await _api.SignInAsync("other");
        var tenant = await owner.CreateTenantAsync();
        var otherTenant = await other.CreateTenantAsync();
        foreach (var name in new[] { "Burger", "Cheeseburger", "Veggie burger", "Fries" })
        {
            await owner.CreateCatalogItemAsync(tenant, name: name);
        }

        await other.CreateCatalogItemAsync(otherTenant, name: "Burger from another business");
        await other.CreateCatalogItemAsync(otherTenant, name: "Other burger");

        // Another tenant's items never appear.
        var all = await ListAsync(owner, tenant, q: "burger");
        Assert.Equal(["Burger", "Cheeseburger", "Veggie burger"], all.Items.Select(i => i.Name["en-US"]));

        var first = await ListAsync(owner, tenant, q: "burger", limit: 1);
        Assert.NotNull(first.NextCursor);

        // The same search after normalization continues; anything else is rejected.
        var same = await ListAsync(owner, tenant, q: " BURGER", limit: 5, cursor: first.NextCursor);
        Assert.Equal(["Cheeseburger", "Veggie burger"], same.Items.Select(i => i.Name["en-US"]));

        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(owner, tenant, $"q=fries&cursor={first.NextCursor}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(owner, tenant, $"cursor={first.NextCursor}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(owner, tenant, $"status=archived&q=burger&cursor={first.NextCursor}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(owner, tenant, "q=burger&cursor=not-a-cursor")).StatusCode);

        // A list cursor doesn't continue a search.
        var list = await ListAsync(owner, tenant, limit: 1);
        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(owner, tenant, $"q=burger&cursor={list.NextCursor}")).StatusCode);

        // Another tenant's search cursor is rejected, for the same text too.
        var foreign = await ListAsync(other, otherTenant, q: "burger", limit: 1);
        Assert.NotNull(foreign.NextCursor);
        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(owner, tenant, $"q=burger&cursor={foreign.NextCursor}")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(owner, tenant, "q=" + new string('a', CatalogItemEndpoints.MaxQueryLength + 1))).StatusCode);
    }

    [Fact]
    public async Task Empty_or_blank_search_lists_as_before()
    {
        using var owner = await _api.SignInAsync("owner");
        var tenant = await owner.CreateTenantAsync();
        foreach (var name in new[] { "Cake", "Apple pie", "Brownie" })
        {
            await owner.CreateCatalogItemAsync(tenant, name: name);
        }

        var plain = await ListAsync(owner, tenant, limit: 2);
        foreach (var q in new[] { "", "%20%20" })
        {
            var page = await owner.GetJsonAsync<ItemPageResponse>($"/api/catalog/items?status=active&limit=2&q={q}", tenant);
            Assert.Equal(plain.Items.Select(i => i.Id), page.Items.Select(i => i.Id));

            // Its cursor is a list cursor and continues the plain list.
            var rest = await ListAsync(owner, tenant, cursor: page.NextCursor);
            Assert.Equal(["Cake"], rest.Items.Select(i => i.Name["en-US"]));
        }
    }

    [Fact]
    public async Task Search_stops_at_the_examination_cap_and_continues_from_the_last_examined_item()
    {
        using var owner = await _api.SignInAsync("owner");
        var tenant = await owner.CreateTenantAsync();
        foreach (var name in new[] { "Apple", "Banana", "Cherry", "Date", "Elderberry", "Zucchini match" })
        {
            await owner.CreateCatalogItemAsync(tenant, name: name);
        }

        // The service with a cap of 2 (the endpoint uses SearchExamineCap = 1,000).
        await using var scope = _api.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
        var items = scope.ServiceProvider.GetRequiredService<CatalogItemService>();

        var pages = new List<int>();
        var found = new List<string>();
        string? cursor = null;
        do
        {
            var (page, next) = await items.SearchAsync("active", "match", limit: 50, examineCap: 2, cursor, Ct);
            pages.Add(page.Count);
            found.AddRange(page.Select(i => i.Name["en-US"]));
            cursor = next;
            Assert.True(pages.Count < 10);
        }
        while (cursor is not null);

        // Six items, two per request: empty pages still return a cursor until the end is reached (DynamoDB may
        // need one more empty call to confirm the end when the cap lands on the last item).
        Assert.Equal([0, 0, 1], pages.Take(3));
        Assert.All(pages.Skip(3), count => Assert.Equal(0, count));
        Assert.Equal(["Zucchini match"], found);

        // Cap reached with fewer matches than the limit: a cursor still comes back (Apple, Banana, Cherry examined).
        var (capped, capCursor) = await items.SearchAsync("active", "a", limit: 50, examineCap: 3, null, Ct);
        Assert.Equal(["Apple", "Banana"], capped.Select(i => i.Name["en-US"]));
        Assert.NotNull(capCursor);
        var (rest, _) = await items.SearchAsync("active", "a", limit: 50, examineCap: 3, capCursor, Ct);
        Assert.Equal(["Date", "Zucchini match"], rest.Select(i => i.Name["en-US"]));
        Assert.Equal(1000, CatalogItemEndpoints.SearchExamineCap);
    }

    private static Task<HttpResponseMessage> Raw(ApiClient client, Guid tenant, string query) =>
        client.SendAsync(HttpMethod.Get, $"/api/catalog/items?{query}", tenant);

    private static async Task<ItemPageResponse> ListAsync(
        ApiClient client, Guid tenant, string status = "active", string? q = null, int limit = 50, string? cursor = null) =>
        await client.GetJsonAsync<ItemPageResponse>(
            $"/api/catalog/items?status={status}&limit={limit}"
            + (q is null ? string.Empty : "&q=" + Uri.EscapeDataString(q))
            + (cursor is null ? string.Empty : "&cursor=" + cursor),
            tenant);
}
