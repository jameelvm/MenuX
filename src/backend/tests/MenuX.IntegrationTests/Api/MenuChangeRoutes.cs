using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MenuX.Menus.Endpoints;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.IntegrationTests.Api;

/// <summary>A menu built for route tests: section 1 holds item 1, section 2 is empty, item 2 is in the catalog but not on the menu.</summary>
internal sealed record RouteMenu(Guid Id, long DraftVersion, Guid[] LocationIds, Guid Section1, Guid Section2, Guid Item1, Guid Item2);

/// <summary>
/// Every menu-changing route with a valid body (shared by the protected D5-8 scope tests and the D5-2
/// <c>changeSeq</c> tests). <see cref="RegisteredChangeRoutes"/> lets a test fail when a route is added
/// without being listed here.
/// </summary>
internal static partial class MenuChangeRoutes
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static IReadOnlyDictionary<string, Func<RouteMenu, object?>> Routes { get; } = new Dictionary<string, Func<RouteMenu, object?>>(StringComparer.Ordinal)
    {
        ["PUT /api/menus/{menuId:guid}"] = m => new { name = Text("Renamed"), draftVersion = m.DraftVersion },
        ["PUT /api/menus/{menuId:guid}/locations"] = m => new { locationIds = m.LocationIds, draftVersion = m.DraftVersion },
        ["PUT /api/menus/{menuId:guid}/schedule"] = m => new { schedule = (object?)null, draftVersion = m.DraftVersion },
        ["PUT /api/menus/{menuId:guid}/design"] = m => new { design = new { template = "classic-heritage" }, draftVersion = m.DraftVersion },
        ["POST /api/menus/{menuId:guid}/archive"] = m => new { draftVersion = m.DraftVersion },
        ["POST /api/menus/{menuId:guid}/restore"] = m => new { draftVersion = m.DraftVersion },
        ["POST /api/menus/{menuId:guid}/sections"] = m => new { name = Text("Desserts"), draftVersion = m.DraftVersion },
        ["PUT /api/menus/{menuId:guid}/sections/{sectionId:guid}"] = m => new { name = Text("Mains!"), draftVersion = m.DraftVersion },
        ["DELETE /api/menus/{menuId:guid}/sections/{sectionId:guid}"] = _ => null,
        ["POST /api/menus/{menuId:guid}/sections/{sectionId:guid}/move"] = m => new { afterSectionId = m.Section2, draftVersion = m.DraftVersion },
        ["POST /api/menus/{menuId:guid}/sections/{sectionId:guid}/items"] = m => new { itemId = m.Item2, draftVersion = m.DraftVersion },
        ["PUT /api/menus/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}"] = m => new { hidden = true, draftVersion = m.DraftVersion },
        ["DELETE /api/menus/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}"] = _ => null,
        ["POST /api/menus/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}/move"] = m => new { toSectionId = m.Section2, draftVersion = m.DraftVersion },
        ["PUT /api/menus/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}/sold-out"] = m => new { soldOut = true, draftVersion = m.DraftVersion },
    };

    /// <summary>Every non-GET route under <c>/api/menus/{menuId}</c> that the app registers.</summary>
    /// <summary>
    /// Non-GET routes under <c>/api/menus/{menuId}</c> that change the draft. Publishing routes (tag
    /// <c>Publishing</c>) are not draft changes: they are listed and scope-tested by
    /// <see cref="Publishing.PublishRequestTests.PublishingWriteRoutes"/> instead.
    /// </summary>
    public static HashSet<string> RegisteredChangeRoutes(IServiceProvider services) => WriteRoutes(services, publishing: false);

    /// <summary>Non-GET routes under <c>/api/menus/{menuId}</c> with (or without) the <c>Publishing</c> tag.</summary>
    public static HashSet<string> WriteRoutes(IServiceProvider services, bool publishing) =>
        services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/menus/{menuId", StringComparison.Ordinal) == true)
            .Where(e => (e.Metadata.GetMetadata<ITagsMetadata>()?.Tags.Contains("Publishing") == true) == publishing)
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                .Where(m => m != "GET")
                .Select(m => $"{m} {e.RoutePattern.RawText}"))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The owner builds a menu: sections "Mains" (item 1) and "Sides", assigned to <paramref name="locations"/>.</summary>
    public static async Task<RouteMenu> BuildAsync(ApiClient owner, Guid tenant, Guid item1, Guid item2, Guid[] locations)
    {
        var created = await owner.SendAsync(HttpMethod.Post, "/api/menus", tenant, new { name = Text("Lunch") });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var menu = (await created.Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!;
        menu = await OkAsync(owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, new { name = Text("Mains"), draftVersion = menu.DraftVersion }));
        menu = await OkAsync(owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant, new { name = Text("Sides"), draftVersion = menu.DraftVersion }));
        menu = await OkAsync(owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{menu.Sections[0].Id}/items", tenant, new { itemId = item1, draftVersion = menu.DraftVersion }));
        if (locations.Length > 0)
        {
            menu = await OkAsync(owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", tenant, new { locationIds = locations, draftVersion = menu.DraftVersion }));
        }

        return new RouteMenu(menu.Id, menu.DraftVersion, locations, menu.Sections[0].Id, menu.Sections[1].Id, item1, item2);
    }

    /// <summary>Sends <paramref name="route"/> for <paramref name="menu"/>; <paramref name="omitVersion"/> drops <c>draftVersion</c> from the request.</summary>
    public static Task<HttpResponseMessage> SendAsync(ApiClient member, Guid tenant, string route, RouteMenu menu, object? body, bool omitVersion = false)
    {
        var space = route.IndexOf(' ', StringComparison.Ordinal);
        var method = new HttpMethod(route[..space]);
        var url = RouteParameter().Replace(route[(space + 1)..], match => match.Groups[1].Value switch
        {
            "menuId" => menu.Id.ToString(),
            "sectionId" => menu.Section1.ToString(),
            "itemId" => menu.Item1.ToString(),
            var other => throw new InvalidOperationException($"No sample for {other}."),
        });

        if (method == HttpMethod.Delete)
        {
            return member.SendAsync(method, omitVersion ? url : $"{url}?draftVersion={menu.DraftVersion}", tenant);
        }

        if (omitVersion && body is not null)
        {
            var json = JsonSerializer.SerializeToNode(body)!.AsObject();
            json.Remove("draftVersion");
            body = json;
        }

        return member.SendAsync(method, url, tenant, body);
    }

    public static Dictionary<string, string> Text(string value) => new() { ["en-US"] = value };

    private static async Task<MenuDraftResponse> OkAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!;
    }

    [GeneratedRegex("[{]([A-Za-z]+)(:[^}]*)?[}]")]
    private static partial Regex RouteParameter();
}
