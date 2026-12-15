using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Tenancy;
using MenuX.Infrastructure.Web;
using MenuX.IntegrationTests.Dynamo;
using MenuX.Menus.Endpoints;
using MenuX.Menus.Infrastructure;

namespace MenuX.IntegrationTests.Api;

/// <summary>
/// D5-8 location scope for menus (doc 13 §1h; refined by the product owner 2026-12-12). Protected tests
/// (doc 10 §12.2 item 8): a location-limited member may create no menus and change a menu only when all of its
/// locations, and for assignment all requested ones, are in their scope; a menu with no locations is
/// tenant-wide. Answer order 404 → 403 → 400 → 409; a refused request changes nothing (no draft version, no
/// audit entry, no DynamoDB item). Every menu-changing route must be in <see cref="MenuChangeRoutes.Routes"/>.
/// </summary>
public sealed class MenuLocationScopeTests(PostgresFixture db) : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ApiFactory _api = new(db);

    public void Dispose() => _api.Dispose();

    // ---- the rule -------------------------------------------------------------------------------------

    [Fact]
    public void CanAccessAllLocations_needs_a_non_empty_set_within_the_scope_for_limited_members()
    {
        Guid downtown = Guid.CreateVersion7(), airport = Guid.CreateVersion7();
        var unrestricted = Context(null);
        var limited = Context([downtown]);

        Assert.True(unrestricted.CanAccessAllLocations([]));
        Assert.True(unrestricted.CanAccessAllLocations([downtown, airport]));
        Assert.False(limited.CanAccessAllLocations([])); // tenant-wide
        Assert.True(limited.CanAccessAllLocations([downtown]));
        Assert.True(limited.CanAccessAllLocations([downtown, downtown]));
        Assert.False(limited.CanAccessAllLocations([downtown, airport])); // partial overlap
        Assert.False(limited.CanAccessAllLocations([airport]));
    }

    // ---- creation ------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_unrestricted_members_can_create_menus()
    {
        var w = await WorldAsync("create");
        var menusBefore = await MenuIdsAsync(w);
        var auditBefore = await AuditAsync(w);

        // A limited editor: 403, even with an invalid body (403 before 400).
        var refused = await w.DowntownEditor.SendAsync(HttpMethod.Post, "/api/menus", w.Tenant, new { name = Text("Lunch") });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("location limit", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.DowntownEditor.SendAsync(HttpMethod.Post, "/api/menus", w.Tenant, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.BothEditor.SendAsync(HttpMethod.Post, "/api/menus", w.Tenant, new { name = Text("Lunch") })).StatusCode);

        Assert.Equal(menusBefore, await MenuIdsAsync(w));
        Assert.Equal(auditBefore, await AuditAsync(w));

        // An editor without a location limit can.
        Assert.Equal(HttpStatusCode.Created, (await w.Editor.SendAsync(HttpMethod.Post, "/api/menus", w.Tenant, new { name = Text("Lunch") })).StatusCode);
    }

    // ---- every change route --------------------------------------------------------------------------

    [Fact]
    public void Every_change_route_is_covered_by_these_tests()
    {
        var changeRoutes = MenuChangeRoutes.RegisteredChangeRoutes(_api.Services);

        Assert.NotEmpty(changeRoutes);
        Assert.Equal(changeRoutes.Order(StringComparer.Ordinal), MenuChangeRoutes.Routes.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Limited_members_cant_change_menus_without_locations_or_with_locations_outside_their_scope()
    {
        var w = await WorldAsync("refused");
        var unassigned = await MenuAsync(w, []);
        var both = await MenuAsync(w, [w.Downtown, w.Airport]);
        var airport = await MenuAsync(w, [w.Airport]);
        var auditBefore = await AuditAsync(w);
        var stateBefore = await TenantItemsAsync(w.Tenant);

        var failures = new List<string>();
        foreach (var (member, who, menus) in new[]
        {
            (w.DowntownEditor, "downtown editor", new[] { unassigned, both, airport }),
            (w.BothEditor, "downtown+airport editor", new[] { unassigned }),
            (w.DowntownStaff, "downtown staff (sold-out)", new[] { unassigned, both, airport }),
        })
        {
            foreach (var menu in menus)
            {
                foreach (var (route, body) in MenuChangeRoutes.Routes)
                {
                    if (member == w.DowntownStaff && !route.EndsWith("/sold-out", StringComparison.Ordinal))
                    {
                        continue; // staff lack menu.edit: 403 from the permission check, not from the scope
                    }

                    // Valid request, stale version, missing version: 403 every time (403 before 400 and 409).
                    foreach (var (variant, draftVersion) in new[] { ("valid", menu.DraftVersion), ("stale", menu.DraftVersion - 1), ("no version", (long?)null) })
                    {
                        var response = await MenuChangeRoutes.SendAsync(member, w.Tenant, route, menu, body(menu with { DraftVersion = draftVersion ?? 0 }), omitVersion: draftVersion is null);
                        if (response.StatusCode != HttpStatusCode.Forbidden)
                        {
                            failures.Add($"{who} · menu at [{Names(w, menu)}] · {route} · {variant}: {(int)response.StatusCode}");
                        }
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, "Expected 403:\n" + string.Join('\n', failures));

        // Zero side effects: same items, same versions, no audit entry.
        Assert.Equal(stateBefore, await TenantItemsAsync(w.Tenant));
        Assert.Equal(auditBefore, await AuditAsync(w));
    }

    [Fact]
    public async Task Members_can_change_menus_whose_locations_are_all_in_their_scope()
    {
        var w = await WorldAsync("allowed");
        var failures = new List<string>();
        foreach (var (member, who, locations) in new[]
        {
            (w.DowntownEditor, "downtown editor", new[] { w.Downtown }),
            (w.BothEditor, "downtown+airport editor", new[] { w.Downtown }),
            (w.BothEditor, "downtown+airport editor", new[] { w.Downtown, w.Airport }),
            (w.Editor, "unrestricted editor", Array.Empty<Guid>()),
            (w.Editor, "unrestricted editor", new[] { w.Downtown, w.Airport }),
        })
        {
            foreach (var (route, body) in MenuChangeRoutes.Routes)
            {
                var menu = await MenuAsync(w, locations); // fresh menu per route: changes don't interfere
                var response = await MenuChangeRoutes.SendAsync(member, w.Tenant, route, menu, body(menu));
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    failures.Add($"{who} · menu at [{Names(w, menu)}] · {route}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
                }
            }
        }

        // Limited staff: sold-out on a menu within their scope.
        var downtownMenu = await MenuAsync(w, [w.Downtown]);
        var soldOut = MenuChangeRoutes.Routes.Single(r => r.Key.EndsWith("/sold-out", StringComparison.Ordinal));
        var staffResponse = await MenuChangeRoutes.SendAsync(w.DowntownStaff, w.Tenant, soldOut.Key, downtownMenu, soldOut.Value(downtownMenu));
        if (staffResponse.StatusCode != HttpStatusCode.OK)
        {
            failures.Add($"downtown staff · sold-out: {(int)staffResponse.StatusCode}");
        }

        Assert.True(failures.Count == 0, "Expected 200:\n" + string.Join('\n', failures));
    }

    // ---- location assignment -------------------------------------------------------------------------

    [Fact]
    public async Task Assignment_needs_the_current_and_the_requested_locations_in_scope()
    {
        var w = await WorldAsync("assign");
        var downtownMenu = await MenuAsync(w, [w.Downtown]);
        var airportMenu = await MenuAsync(w, [w.Airport]);
        var auditBefore = await AuditAsync(w);
        var stateBefore = await TenantItemsAsync(w.Tenant);

        async Task<HttpStatusCode> AssignAsync(ApiClient member, RouteMenu menu, Guid[] locationIds, long? draftVersion = null) =>
            (await member.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", w.Tenant,
                new { locationIds, draftVersion = draftVersion ?? menu.DraftVersion })).StatusCode;

        // Requested set outside the scope.
        Assert.Equal(HttpStatusCode.Forbidden, await AssignAsync(w.DowntownEditor, downtownMenu, [w.Downtown, w.Airport]));
        Assert.Equal(HttpStatusCode.Forbidden, await AssignAsync(w.DowntownEditor, downtownMenu, [w.Airport]));
        Assert.Equal(HttpStatusCode.Forbidden, await AssignAsync(w.DowntownEditor, downtownMenu, [])); // tenant-wide
        Assert.Equal(HttpStatusCode.Forbidden, await AssignAsync(w.DowntownEditor, downtownMenu, [Guid.CreateVersion7()]));
        Assert.Equal(HttpStatusCode.Forbidden, await AssignAsync(w.DowntownEditor, downtownMenu, [w.Downtown, w.Airport], downtownMenu.DraftVersion - 1)); // 403 before 409
        // Current set outside the scope, even when the requested one is inside.
        Assert.Equal(HttpStatusCode.Forbidden, await AssignAsync(w.DowntownEditor, airportMenu, [w.Downtown]));

        Assert.Equal(stateBefore, await TenantItemsAsync(w.Tenant));
        Assert.Equal(auditBefore, await AuditAsync(w));

        // Within scope.
        Assert.Equal(HttpStatusCode.OK, await AssignAsync(w.DowntownEditor, downtownMenu, [w.Downtown]));
        Assert.Equal(HttpStatusCode.OK, await AssignAsync(w.BothEditor, airportMenu, [w.Downtown, w.Airport]));
    }

    [Fact]
    public async Task Requested_locations_must_belong_to_the_tenant_whatever_the_scope()
    {
        var w = await WorldAsync("foreign");
        using var other = await _api.SignInAsync("menu-scope-foreign-other");
        var otherTenant = await other.CreateTenantAsync();
        var foreign = await other.CreateLocationAsync(otherTenant, "foreign");

        // membership_locations has no foreign key to locations, so a scope can name a location that isn't
        // the tenant's: the scope check passes, the tenant check still refuses it (400, not a write).
        using var oddScope = await _api.SignInAsync("menu-scope-foreign-odd");
        await TestDb.AddMemberAsync(db, w.Tenant, oddScope.UserId, TestDb.EditorRole, [w.Downtown, foreign]);
        var menu = await MenuAsync(w, [w.Downtown]);
        var stateBefore = await TenantItemsAsync(w.Tenant);

        var response = await oddScope.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", w.Tenant,
            new { locationIds = new[] { w.Downtown, foreign }, draftVersion = menu.DraftVersion });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("locationIds", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Unrestricted: another tenant's location or an unknown one is 400 as well.
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Editor.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", w.Tenant,
            new { locationIds = new[] { foreign }, draftVersion = menu.DraftVersion })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Editor.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", w.Tenant,
            new { locationIds = new[] { Guid.CreateVersion7() }, draftVersion = menu.DraftVersion })).StatusCode);

        Assert.Equal(stateBefore, await TenantItemsAsync(w.Tenant));
    }

    // ---- answer order --------------------------------------------------------------------------------

    [Fact]
    public async Task Answers_come_in_the_order_404_403_400_409()
    {
        var w = await WorldAsync("order");
        var airportMenu = await MenuAsync(w, [w.Airport]);
        var downtownMenu = await MenuAsync(w, [w.Downtown]);
        var stateBefore = await TenantItemsAsync(w.Tenant);
        var stale = downtownMenu.DraftVersion - 1;

        // 404: no such menu, even for a member who would be refused by scope.
        Assert.Equal(HttpStatusCode.NotFound, (await w.DowntownEditor.SendAsync(HttpMethod.Put, $"/api/menus/{Guid.CreateVersion7()}", w.Tenant,
            new { name = Text("X"), draftVersion = 1 })).StatusCode);
        // 403: outside the scope, with an invalid body and a stale version.
        Assert.Equal(HttpStatusCode.Forbidden, (await w.DowntownEditor.SendAsync(HttpMethod.Put, $"/api/menus/{airportMenu.Id}", w.Tenant,
            new { name = Text(""), draftVersion = airportMenu.DraftVersion - 1 })).StatusCode);
        // 403 before a missing section (404 only after the scope check).
        Assert.Equal(HttpStatusCode.Forbidden, (await w.DowntownEditor.SendAsync(HttpMethod.Put, $"/api/menus/{airportMenu.Id}/sections/{Guid.CreateVersion7()}", w.Tenant,
            new { name = Text("X"), draftVersion = airportMenu.DraftVersion })).StatusCode);
        // 400: in scope, invalid body and a stale version.
        Assert.Equal(HttpStatusCode.BadRequest, (await w.DowntownEditor.SendAsync(HttpMethod.Put, $"/api/menus/{downtownMenu.Id}", w.Tenant,
            new { name = Text(""), draftVersion = stale })).StatusCode);
        // 409: in scope, valid body, stale version.
        var conflict = await w.DowntownEditor.SendAsync(HttpMethod.Put, $"/api/menus/{downtownMenu.Id}", w.Tenant, new { name = Text("X"), draftVersion = stale });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var problem = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync(Ct));
        Assert.Equal(MenuEndpoints.VersionConflictCode, problem.RootElement.GetProperty("code").GetString());

        Assert.Equal(stateBefore, await TenantItemsAsync(w.Tenant));
    }

    // ---- tenants -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_limited_member_gets_404_for_another_tenants_menus()
    {
        var w = await WorldAsync("tenants");
        using var otherOwner = await _api.SignInAsync("menu-scope-tenants-other");
        var otherTenant = await otherOwner.CreateTenantAsync();
        var otherMenu = (await (await otherOwner.SendAsync(HttpMethod.Post, "/api/menus", otherTenant, new { name = Text("Theirs") }))
            .Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!;

        // Own tenant selected, other tenant's menu ID; other tenant selected (not a member).
        Assert.Equal(HttpStatusCode.NotFound, (await w.DowntownEditor.SendAsync(HttpMethod.Put, $"/api/menus/{otherMenu.Id}", w.Tenant,
            new { name = Text("X"), draftVersion = otherMenu.DraftVersion })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.DowntownEditor.SendAsync(HttpMethod.Put, $"/api/menus/{otherMenu.Id}", otherTenant,
            new { name = Text("X"), draftVersion = otherMenu.DraftVersion })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.DowntownEditor.SendAsync(HttpMethod.Post, "/api/menus", otherTenant, new { name = Text("X") })).StatusCode);

        var after = await otherOwner.GetJsonAsync<MenuDraftResponse>($"/api/menus/{otherMenu.Id}", otherTenant);
        Assert.Equal(("Theirs", otherMenu.DraftVersion), (after.Name["en-US"], after.DraftVersion));
    }

    // ---- world -----------------------------------------------------------------------------------------

    private sealed record World(
        Guid Tenant, Guid Downtown, Guid Airport, Guid Item1, Guid Item2,
        ApiClient Owner, ApiClient Editor, ApiClient DowntownEditor, ApiClient BothEditor, ApiClient DowntownStaff);

    private async Task<World> WorldAsync(string name)
    {
        var owner = await _api.SignInAsync($"menu-scope-{name}-owner");
        var editor = await _api.SignInAsync($"menu-scope-{name}-editor");
        var downtownEditor = await _api.SignInAsync($"menu-scope-{name}-downtown-editor");
        var bothEditor = await _api.SignInAsync($"menu-scope-{name}-both-editor");
        var downtownStaff = await _api.SignInAsync($"menu-scope-{name}-downtown-staff");
        var tenant = await owner.CreateTenantAsync();
        var downtown = await owner.CreateLocationAsync(tenant, "downtown");
        var airport = await owner.CreateLocationAsync(tenant, "airport");
        await TestDb.AddMemberAsync(db, tenant, editor.UserId, TestDb.EditorRole);
        await TestDb.AddMemberAsync(db, tenant, downtownEditor.UserId, TestDb.EditorRole, downtown);
        await TestDb.AddMemberAsync(db, tenant, bothEditor.UserId, TestDb.EditorRole, [downtown, airport]);
        await TestDb.AddMemberAsync(db, tenant, downtownStaff.UserId, TestDb.StaffRole, downtown);
        var item1 = await owner.CreateCatalogItemAsync(tenant, name: "Burger");
        var item2 = await owner.CreateCatalogItemAsync(tenant, name: "Fries");
        return new World(tenant, downtown, airport, item1, item2, owner, editor, downtownEditor, bothEditor, downtownStaff);
    }

    /// <summary>A menu built by the owner: two sections, item 1 in section 1, assigned to <paramref name="locations"/>.</summary>
    private static Task<RouteMenu> MenuAsync(World w, Guid[] locations) =>
        MenuChangeRoutes.BuildAsync(w.Owner, w.Tenant, w.Item1, w.Item2, locations);

    private static string Names(World w, RouteMenu menu) =>
        string.Join(", ", menu.LocationIds.Select(l => l == w.Downtown ? "downtown" : l == w.Airport ? "airport" : l.ToString()));

    private static async Task<string[]> MenuIdsAsync(World w) =>
        [.. (await w.Owner.GetJsonAsync<MenuListResponse>("/api/menus", w.Tenant)).Menus.Select(m => m.Id.ToString()).Order(StringComparer.Ordinal)];

    /// <summary>The tenant's audit trail (IDs and actions), read by the owner.</summary>
    private static async Task<string> AuditAsync(World w) =>
        string.Join('\n', (await w.Owner.GetJsonAsync<List<MenuX.Audit.Endpoints.AuditEndpoints.AuditEventResponse>>("/api/audit?limit=200", w.Tenant))
            .Select(e => $"{e.Id} {e.Action}"));

    /// <summary>Every item of the tenant in the Menus table (strongly consistent scan), serialized in key order.</summary>
    private static async Task<string> TenantItemsAsync(Guid tenant)
    {
        var items = new List<Dictionary<string, AttributeValue>>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await DynamoDbFixture.Current.Client.ScanAsync(new ScanRequest
            {
                TableName = DynamoDbFixture.Table(MenusTable.Name),
                FilterExpression = "#t = :t",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#t"] = DynamoKeys.TenantPk },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = new(DynamoKeys.TenantPartition(tenant)) },
                ConsistentRead = true,
                ExclusiveStartKey = start,
            }, Ct);
            items.AddRange(page.Items);
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);

        Assert.NotEmpty(items);
        var text = new StringBuilder();
        foreach (var item in items.OrderBy(i => i[DynamoKeys.TenantSk].S, StringComparer.Ordinal))
        {
            foreach (var (name, value) in item.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                text.Append(name).Append('=').Append(Render(value)).Append(';');
            }

            text.Append('\n');
        }

        return text.ToString();
    }

    private static string Render(AttributeValue value) =>
        value.S ?? value.N ?? (value.BOOL is { } b ? b.ToString() : null)
        ?? (value.M is { Count: > 0 } m ? "{" + string.Join(',', m.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}:{Render(a.Value)}")) + "}" : null)
        ?? (value.L is { Count: > 0 } l ? "[" + string.Join(',', l.Select(Render)) + "]" : null)
        ?? (value.SS is { Count: > 0 } ss ? "<" + string.Join(',', ss.Order(StringComparer.Ordinal)) + ">" : null)
        ?? (value.NULL == true ? "null" : "?");

    private static Dictionary<string, string> Text(string value) => new() { ["en-US"] = value };

    private static TenantContext Context(Guid[]? scope)
    {
        var context = new TenantContext();
        context.Apply(new TenantContextValues(Guid.CreateVersion7(), Guid.CreateVersion7(), LocationScope: scope));
        return context;
    }
}
