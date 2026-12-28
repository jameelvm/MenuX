using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.IntegrationTests.Dynamo;
using MenuX.Menus.Endpoints;
using MenuX.Menus.Infrastructure;

namespace MenuX.IntegrationTests.Api;

/// <summary>
/// Menu authoring (week 4; FR-MENU-01, 02, 05, 06, 09; D4-1…D4-6): menus, sections, placements, ordering,
/// locations, schedules, sold-out, and menu-level optimistic locking (protected test group 6, doc 10 §12.2).
/// </summary>
public sealed class MenuApiTests(PostgresFixture db) : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ApiFactory _api = new(db);

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task A_menu_with_sections_and_items_is_built_and_read_back_in_order()
    {
        using var editor = await _api.SignInAsync("menu-builder");
        var tenant = await editor.CreateTenantAsync();
        var burger = await editor.CreateCatalogItemAsync(tenant, name: "Burger");
        var fries = await editor.CreateCatalogItemAsync(tenant, name: "Fries");
        var soda = await editor.CreateCatalogItemAsync(tenant, name: "Soda");

        var menu = await CreateMenuAsync(editor, tenant, "Lunch");
        Assert.Equal((1L, true, "draft"), (menu.DraftVersion, menu.HasUnpublishedChanges, menu.Status));

        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, Section("Mains", menu.DraftVersion)));
        var mains = menu.Sections[0].Id;
        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, Section("Drinks", menu.DraftVersion)));
        var drinks = menu.Sections[1].Id;
        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, new
        {
            name = Text("Starters"), draftVersion = menu.DraftVersion, first = true,
        }));
        Assert.Equal(["Starters", "Mains", "Drinks"], menu.Sections.Select(s => s.Name["en-US"]));

        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{mains}/items", tenant,
            new { itemId = burger, priceOverride = new { amount = 1499, currency = "USD" }, draftVersion = menu.DraftVersion }));
        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{mains}/items", tenant, new { itemId = fries, draftVersion = menu.DraftVersion }));
        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{drinks}/items", tenant, new { itemId = soda, draftVersion = menu.DraftVersion }));

        // Reorder: fries before burger, drinks to the top, soda into mains after burger.
        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{mains}/items/{fries}/move", tenant, new { draftVersion = menu.DraftVersion }));
        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{drinks}/move", tenant, new { draftVersion = menu.DraftVersion }));
        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{drinks}/items/{soda}/move", tenant,
            new { toSectionId = mains, afterItemId = burger, draftVersion = menu.DraftVersion }));

        var read = await editor.GetJsonAsync<MenuDraftResponse>($"/api/menus/{menu.Id}", tenant);
        Assert.Equal(["Drinks", "Starters", "Mains"], read.Sections.Select(s => s.Name["en-US"]));
        Assert.Empty(read.Sections[0].Items);
        Assert.Equal([fries, burger, soda], read.Sections[2].Items.Select(i => i.ItemId));
        Assert.Equal(new MenuPriceResponse(1499, "USD"), read.Sections[2].Items[1].PriceOverride);
        Assert.Equal(10L, read.DraftVersion); // created at 1, nine changes
        Assert.True(read.HasUnpublishedChanges);

        // Edit, remove; removing a section removes its placements (the catalog items stay).
        read = await OkAsync(editor.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/sections/{mains}/items/{burger}", tenant,
            new { priceOverride = (object?)null, hidden = true, draftVersion = read.DraftVersion }));
        Assert.Equal((null, true), (read.Sections[2].Items[1].PriceOverride, read.Sections[2].Items[1].Hidden));
        read = await OkAsync(editor.SendAsync(HttpMethod.Delete, $"/api/menus/{menu.Id}/sections/{mains}/items/{fries}?draftVersion={read.DraftVersion}", tenant));
        read = await OkAsync(editor.SendAsync(HttpMethod.Delete, $"/api/menus/{menu.Id}/sections/{mains}?draftVersion={read.DraftVersion}", tenant));
        Assert.Equal(["Drinks", "Starters"], read.Sections.Select(s => s.Name["en-US"]));
        Assert.Equal(HttpStatusCode.OK, (await editor.SendAsync(HttpMethod.Get, $"/api/catalog/items/{burger}", tenant)).StatusCode);
        Assert.Equal(0, await PlacementCountAsync(tenant, menu.Id));

        var list = await editor.GetJsonAsync<MenuListResponse>("/api/menus", tenant);
        Assert.Equal(menu.Id, Assert.Single(list.Menus).Id);
    }

    [Fact]
    public async Task Stale_or_concurrent_edits_are_rejected_with_the_current_version()
    {
        using var editor = await _api.SignInAsync("menu-concurrency");
        var tenant = await editor.CreateTenantAsync();
        var menu = await CreateMenuAsync(editor, tenant, "Dinner");
        var loaded = menu.DraftVersion;

        // Another editor adds a section; this editor's header edit (same loaded version) conflicts: header
        // edits and section edits share the META anchor (PUB-4).
        var changed = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, Section("Mains", loaded)));
        var stale = await editor.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}", tenant, new { name = Text("Supper"), draftVersion = loaded });
        await AssertConflictAsync(stale, changed.DraftVersion);

        // Concurrent saves from the same loaded version: exactly one wins.
        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, Section($"S{i}", changed.DraftVersion))));
        Assert.Equal(1, attempts.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.All(attempts.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        var final = await editor.GetJsonAsync<MenuDraftResponse>($"/api/menus/{menu.Id}", tenant);
        Assert.Equal((changed.DraftVersion + 1, 2), (final.DraftVersion, final.Sections.Count));

        // The version is required.
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}", tenant, new { name = Text("X") })).StatusCode);
    }

    [Fact]
    public async Task Placements_need_an_active_item_of_this_tenant()
    {
        using var editor = await _api.SignInAsync("menu-items");
        using var other = await _api.SignInAsync("menu-items-other");
        var tenant = await editor.CreateTenantAsync();
        var otherTenant = await other.CreateTenantAsync();
        var foreignItem = await other.CreateCatalogItemAsync(otherTenant);
        var item = await editor.CreateCatalogItemAsync(tenant);
        var archived = await editor.CreateCatalogItemAsync(tenant, name: "Old");
        Assert.Equal(HttpStatusCode.OK, (await editor.SendAsync(HttpMethod.Post, $"/api/catalog/items/{archived}/archive", tenant, new { version = 1 })).StatusCode);

        var menu = await CreateMenuAsync(editor, tenant, "Lunch");
        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, Section("Mains", menu.DraftVersion)));
        var section = menu.Sections[0].Id;
        var url = $"/api/menus/{menu.Id}/sections/{section}/items";

        foreach (var (label, body) in new (string, object)[]
        {
            ("another tenant's item", new { itemId = foreignItem, draftVersion = menu.DraftVersion }),
            ("archived item", new { itemId = archived, draftVersion = menu.DraftVersion }),
            ("unknown item", new { itemId = Guid.NewGuid(), draftVersion = menu.DraftVersion }),
            ("no item", new { draftVersion = menu.DraftVersion }),
            ("wrong currency", new { itemId = item, priceOverride = new { amount = 100, currency = "EUR" }, draftVersion = menu.DraftVersion }),
            ("negative price", new { itemId = item, priceOverride = new { amount = -1 }, draftVersion = menu.DraftVersion }),
        })
        {
            var response = await editor.SendAsync(HttpMethod.Post, url, tenant, body);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{label}: {(int)response.StatusCode}");
        }

        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, url, tenant, new { itemId = item, draftVersion = menu.DraftVersion }));
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.SendAsync(HttpMethod.Post, url, tenant, new { itemId = item, draftVersion = menu.DraftVersion })).StatusCode); // once per section

        // Archiving an item later doesn't remove it from menus.
        Assert.Equal(HttpStatusCode.OK, (await editor.SendAsync(HttpMethod.Post, $"/api/catalog/items/{item}/archive", tenant, new { version = 1 })).StatusCode);
        Assert.Equal(item, Assert.Single((await editor.GetJsonAsync<MenuDraftResponse>($"/api/menus/{menu.Id}", tenant)).Sections[0].Items).ItemId);
    }

    [Fact]
    public async Task An_items_placements_list_its_menus_and_sections_within_the_tenant()
    {
        using var editor = await _api.SignInAsync("menu-placements");
        using var other = await _api.SignInAsync("menu-placements-other");
        var tenant = await editor.CreateTenantAsync();
        var otherTenant = await other.CreateTenantAsync();
        var burger = await editor.CreateCatalogItemAsync(tenant, name: "Burger");

        var lunch = await CreateMenuAsync(editor, tenant, "Lunch");
        lunch = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{lunch.Id}/sections", tenant, Section("Mains", lunch.DraftVersion)));
        lunch = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{lunch.Id}/sections", tenant, Section("Specials", lunch.DraftVersion)));
        var (mains, specials) = (lunch.Sections[0].Id, lunch.Sections[1].Id);
        lunch = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{lunch.Id}/sections/{mains}/items", tenant,
            new { itemId = burger, priceOverride = new { amount = 1299, currency = "USD" }, draftVersion = lunch.DraftVersion }));
        lunch = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{lunch.Id}/sections/{specials}/items", tenant, new { itemId = burger, draftVersion = lunch.DraftVersion }));

        var dinner = await CreateMenuAsync(editor, tenant, "Dinner");
        dinner = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{dinner.Id}/sections", tenant, Section("Grill", dinner.DraftVersion)));
        dinner = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{dinner.Id}/sections/{dinner.Sections[0].Id}/items", tenant, new { itemId = burger, draftVersion = dinner.DraftVersion }));
        dinner = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{dinner.Id}/archive", tenant, new { draftVersion = dinner.DraftVersion }));

        var placements = (await editor.GetJsonAsync<ItemPlacementsResponse>($"/api/menus/placements?itemId={burger}", tenant)).Placements;
        Assert.Equal(
            [("Lunch", "Mains", "draft"), ("Lunch", "Specials", "draft"), ("Dinner", "Grill", "archived")], // active menus first, then by name
            placements.Select(p => (p.MenuName["en-US"], p.SectionName["en-US"], p.MenuStatus)));
        Assert.Equal(new MenuPriceResponse(1299, "USD"), placements[0].PriceOverride);

        // A removed placement is gone at once (drafts are read strongly consistently).
        lunch = await OkAsync(editor.SendAsync(HttpMethod.Delete, $"/api/menus/{lunch.Id}/sections/{specials}/items/{burger}?draftVersion={lunch.DraftVersion}", tenant));
        placements = (await editor.GetJsonAsync<ItemPlacementsResponse>($"/api/menus/placements?itemId={burger}", tenant)).Placements;
        Assert.Equal(["Mains", "Grill"], placements.Select(p => p.SectionName["en-US"]));

        // Another tenant asking about this tenant's item sees nothing; itemId is required.
        Assert.Empty((await other.GetJsonAsync<ItemPlacementsResponse>($"/api/menus/placements?itemId={burger}", otherTenant)).Placements);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.SendAsync(HttpMethod.Get, "/api/menus/placements", tenant)).StatusCode);
    }

    [Fact]
    public async Task Locations_are_assigned_within_the_tenant_and_the_90_location_limit()
    {
        using var editor = await _api.SignInAsync("menu-locations");
        using var other = await _api.SignInAsync("menu-locations-other");
        var tenant = await editor.CreateTenantAsync();
        var otherTenant = await other.CreateTenantAsync();
        var downtown = await editor.CreateLocationAsync(tenant, "downtown");
        var airport = await editor.CreateLocationAsync(tenant, "airport");
        var foreign = await other.CreateLocationAsync(otherTenant, "foreign");
        var menu = await CreateMenuAsync(editor, tenant, "Lunch");
        var url = $"/api/menus/{menu.Id}/locations";

        Assert.Equal(HttpStatusCode.BadRequest, (await editor.SendAsync(HttpMethod.Put, url, tenant, new { locationIds = new[] { downtown, foreign }, draftVersion = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.SendAsync(HttpMethod.Put, url, tenant,
            new { locationIds = Enumerable.Range(0, 91).Select(_ => Guid.NewGuid()), draftVersion = 1 })).StatusCode); // F4

        menu = await OkAsync(editor.SendAsync(HttpMethod.Put, url, tenant, new { locationIds = new[] { downtown, airport }, draftVersion = 1 }));
        Assert.Equal([downtown, airport], menu.LocationIds);
        Assert.Equal(2, await LocationAssignmentCountAsync(tenant));
        menu = await OkAsync(editor.SendAsync(HttpMethod.Put, url, tenant, new { locationIds = new[] { airport }, draftVersion = menu.DraftVersion }));
        Assert.Equal([airport], menu.LocationIds);
        Assert.Equal(1, await LocationAssignmentCountAsync(tenant));
    }

    [Fact]
    public async Task Schedules_follow_the_approved_rules()
    {
        using var editor = await _api.SignInAsync("menu-schedule");
        var tenant = await editor.CreateTenantAsync();
        var menu = await CreateMenuAsync(editor, tenant, "Late night");
        var url = $"/api/menus/{menu.Id}/schedule";
        Assert.Null(menu.Schedule); // no schedule = always available (D4-6 d)

        // Overnight window (D4-6 b) and a Ramadan override with its own hours (D4-6 c), plus a closed holiday.
        menu = await OkAsync(editor.SendAsync(HttpMethod.Put, url, tenant, new
        {
            schedule = new
            {
                weekly = new[] { new { day = "fri", start = "22:00", end = "02:00" }, new { day = "mon", start = "11:00", end = "15:00" } },
                dateOverrides = new object[]
                {
                    new { from = "2027-02-08", to = "2027-03-09", closed = false, windows = new[] { new { start = "18:00", end = "03:00" } } },
                    new { from = "2027-12-25", to = "2027-12-25", closed = true },
                },
            },
            draftVersion = menu.DraftVersion,
        }));
        Assert.Equal([("fri", "22:00", "02:00"), ("mon", "11:00", "15:00")], menu.Schedule!.Weekly!.Select(w => (w.Day, w.Start, w.End)));
        Assert.Equal([("2027-02-08", false), ("2027-12-25", true)], menu.Schedule.DateOverrides!.Select(o => (o.From, o.Closed ?? false)));

        foreach (var (label, schedule) in new (string, object)[]
        {
            ("start equals end", new { weekly = new[] { new { day = "mon", start = "10:00", end = "10:00" } } }),
            ("unknown day", new { weekly = new[] { new { day = "funday", start = "10:00", end = "11:00" } } }),
            ("bad time", new { weekly = new[] { new { day = "mon", start = "25:00", end = "11:00" } } }),
            ("closed with windows", new { dateOverrides = new[] { new { from = "2027-01-01", to = "2027-01-01", closed = true, windows = new[] { new { start = "10:00", end = "11:00" } } } } }),
            ("open without windows", new { dateOverrides = new[] { new { from = "2027-01-01", to = "2027-01-01", closed = false } } }),
            ("to before from", new { dateOverrides = new[] { new { from = "2027-01-02", to = "2027-01-01", closed = true } } }),
            ("overlapping overrides", new { dateOverrides = new[] { new { from = "2027-01-01", to = "2027-01-10", closed = true }, new { from = "2027-01-10", to = "2027-01-12", closed = true } } }),
        })
        {
            var response = await editor.SendAsync(HttpMethod.Put, url, tenant, new { schedule, draftVersion = menu.DraftVersion });
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{label}: {(int)response.StatusCode}");
        }

        // Clearing the schedule makes the menu always available again.
        menu = await OkAsync(editor.SendAsync(HttpMethod.Put, url, tenant, new { schedule = (object?)null, draftVersion = menu.DraftVersion }));
        Assert.Null(menu.Schedule);
    }

    [Fact]
    public async Task A_design_is_saved_from_the_approved_list_only_and_survives_other_edits()
    {
        using var editor = await _api.SignInAsync("menu-design");
        var tenant = await editor.CreateTenantAsync();
        var list = await editor.GetJsonAsync<DesignListResponse>("/api/menus/designs", tenant);
        var heritage = list.Designs.Single(d => d.Template == "classic-heritage");
        Assert.Equal("classic", heritage.Kind);
        Assert.Equal(heritage.Palettes.Select(p => p.Key), heritage.Options.Single(o => o.Key == "palette").Values);

        var menu = await CreateMenuAsync(editor, tenant, "Dinner");
        Assert.Null(menu.Design); // the standard look
        Assert.Equal([("elegant-heritage", 1, false), ("heritage", 1, true)], heritage.Typographies.Select(t => (t.Key, t.Version, t.IsOwn)));
        var url = $"/api/menus/{menu.Id}/design";
        menu = await OkAsync(editor.SendAsync(HttpMethod.Put, url, tenant, new
        {
            design = new { template = "classic-heritage", options = new { palette = "olive" } }, draftVersion = menu.DraftVersion,
        }));
        Assert.Equal(("classic-heritage", 1), (menu.Design!.Template, menu.Design.Version));
        Assert.Equal([("ornament", "olive"), ("palette", "olive"), ("price", "plain")],
            menu.Design.Options.OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => (o.Key, o.Value))); // the rest are defaults
        Assert.Null(menu.Design.Typography); // the design's own fonts, as before font combinations existed
        menu = await OkAsync(editor.SendAsync(HttpMethod.Put, url, tenant, new
        {
            design = new { template = "classic-heritage", options = new { palette = "olive" }, typography = "elegant-heritage" }, draftVersion = menu.DraftVersion,
        }));
        Assert.Equal(new TypographyResponse("elegant-heritage", 1), menu.Design!.Typography);

        foreach (var (label, design) in new (string, object)[]
        {
            ("no template", new { }),
            ("unknown template", new { template = "coastal-fresh" }),
            ("unknown palette", new { template = "classic-heritage", options = new { palette = "pink" } }),
            ("a colour", new { template = "classic-heritage", options = new { palette = "#ff0000" } }),
            ("unknown option", new { template = "classic-heritage", options = new { css = "body{}" } }),
            ("empty value", new { template = "classic-heritage", options = new { price = (string?)null } }),
            ("fonts of another design", new { template = "classic-heritage", typography = "trattoria" }),
            ("a font name", new { template = "classic-heritage", typography = "Lora" }),
        })
        {
            var refused = await editor.SendAsync(HttpMethod.Put, url, tenant, new { design, draftVersion = menu.DraftVersion });
            Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, $"{label}: {(int)refused.StatusCode}");
        }

        await AssertConflictAsync(await editor.SendAsync(HttpMethod.Put, url, tenant, new { design = (object?)null, draftVersion = 1 }), menu.DraftVersion);
        menu = await OkAsync(editor.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}", tenant, new { name = Text("Supper"), draftVersion = menu.DraftVersion }));
        Assert.Equal("olive", menu.Design!.Options["palette"]);
        Assert.Equal("elegant-heritage", menu.Design.Typography?.Key);

        menu = await OkAsync(editor.SendAsync(HttpMethod.Put, url, tenant, new { design = (object?)null, draftVersion = menu.DraftVersion }));
        Assert.Null(menu.Design);
    }

    [Fact]
    public async Task Sold_out_needs_item_sold_out_and_scoped_staff_only_their_menus()
    {
        using var owner = await _api.SignInAsync("menu-soldout-owner");
        using var staff = await _api.SignInAsync("menu-soldout-staff");
        using var scoped = await _api.SignInAsync("menu-soldout-scoped");
        var tenant = await owner.CreateTenantAsync();
        var downtown = await owner.CreateLocationAsync(tenant, "downtown");
        var airport = await owner.CreateLocationAsync(tenant, "airport");
        await TestDb.AddMemberAsync(db, tenant, staff.UserId, TestDb.StaffRole);
        await TestDb.AddMemberAsync(db, tenant, scoped.UserId, TestDb.StaffRole, scopedLocation: downtown);
        var item = await owner.CreateCatalogItemAsync(tenant);
        var menu = await CreateMenuAsync(owner, tenant, "Lunch");
        menu = await OkAsync(owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, Section("Mains", menu.DraftVersion)));
        var section = menu.Sections[0].Id;
        menu = await OkAsync(owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{section}/items", tenant, new { itemId = item, draftVersion = menu.DraftVersion }));
        menu = await OkAsync(owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", tenant, new { locationIds = new[] { downtown, airport }, draftVersion = menu.DraftVersion }));
        var soldOutUrl = $"/api/menus/{menu.Id}/sections/{section}/items/{item}/sold-out";

        // Staff can read menus and set sold-out, but not edit the menu (menu.edit).
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, Section("X", menu.DraftVersion))).StatusCode);
        menu = await OkAsync(staff.SendAsync(HttpMethod.Put, soldOutUrl, tenant, new { soldOut = true, draftVersion = menu.DraftVersion }));
        Assert.True(menu.Sections[0].Items[0].SoldOut);
        Assert.True(menu.HasUnpublishedChanges); // visible to guests after the next publish (D4-1)

        // Scoped to downtown only: the menu also serves the airport.
        Assert.Equal(HttpStatusCode.Forbidden, (await scoped.SendAsync(HttpMethod.Put, soldOutUrl, tenant, new { soldOut = false, draftVersion = menu.DraftVersion })).StatusCode);
        menu = await OkAsync(owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", tenant, new { locationIds = new[] { downtown }, draftVersion = menu.DraftVersion }));
        menu = await OkAsync(scoped.SendAsync(HttpMethod.Put, soldOutUrl, tenant, new { soldOut = false, draftVersion = menu.DraftVersion }));
        Assert.False(menu.Sections[0].Items[0].SoldOut);
    }

    [Fact]
    public async Task Archived_menus_are_read_only_until_restored()
    {
        using var editor = await _api.SignInAsync("menu-archive");
        var tenant = await editor.CreateTenantAsync();
        var menu = await CreateMenuAsync(editor, tenant, "Brunch");
        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/archive", tenant, new { draftVersion = menu.DraftVersion }));
        Assert.Equal("archived", menu.Status);
        Assert.Empty((await editor.GetJsonAsync<MenuListResponse>("/api/menus", tenant)).Menus);
        Assert.Single((await editor.GetJsonAsync<MenuListResponse>("/api/menus?status=archived", tenant)).Menus);

        Assert.Equal(HttpStatusCode.BadRequest, (await editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, Section("X", menu.DraftVersion))).StatusCode);
        menu = await OkAsync(editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/restore", tenant, new { draftVersion = menu.DraftVersion }));
        Assert.Equal("draft", menu.Status);
        Assert.Equal(HttpStatusCode.OK, (await editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, Section("X", menu.DraftVersion))).StatusCode);
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private static Dictionary<string, string> Text(string value) => new() { ["en-US"] = value };

    private static object Section(string name, long draftVersion) => new { name = Text(name), draftVersion };

    private static async Task<MenuDraftResponse> CreateMenuAsync(ApiClient client, Guid tenant, string name)
    {
        var response = await client.SendAsync(HttpMethod.Post, "/api/menus", tenant, new { name = Text(name) });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!;
    }

    private static async Task<MenuDraftResponse> OkAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!;
    }

    private static async Task AssertConflictAsync(HttpResponseMessage response, long currentVersion)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(MenuEndpoints.VersionConflictCode, problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(currentVersion, problem.RootElement.GetProperty("currentVersion").GetInt64());
    }

    private static async Task<int> PlacementCountAsync(Guid tenant, Guid menuId) =>
        await CountAsync($"{DynamoKeys.TenantPartition(tenant)}#M#{menuId:D}", "PLC#");

    private static async Task<int> LocationAssignmentCountAsync(Guid tenant) =>
        await CountAsync(DynamoKeys.TenantPartition(tenant), "LOCMENU#");

    private static async Task<int> CountAsync(string pk, string skPrefix)
    {
        var response = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
        {
            TableName = DynamoDbFixture.Table(MenusTable.Name),
            KeyConditionExpression = "PK = :p AND begins_with(SK, :s)",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":p"] = new(pk), [":s"] = new(skPrefix) },
            ConsistentRead = true,
            Select = Amazon.DynamoDBv2.Select.COUNT,
        }, Ct);
        return response.Count ?? 0;
    }
}
