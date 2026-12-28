using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Web;
using MenuX.Menus.Application;
using MenuX.Menus.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace MenuX.Menus.Endpoints;

/// <summary>
/// Menu authoring HTTP API (doc 05 §3a: Minimal APIs, HTTP work only; workflows in <see cref="MenuService"/>).
/// Reads need a selected tenant; changes need <c>menu.edit</c>, the sold-out flag <c>item.sold_out</c>.
/// A location-limited member may create no menus and change only menus whose locations are all in their
/// scope (D5-8; reads are not restricted). Every change returns the whole updated draft.
/// </summary>
public static class MenuEndpoints
{
    /// <summary>Problem-details <c>code</c> for a stale draft version (T9, approved 2026-12-06).</summary>
    public const string VersionConflictCode = "version_conflict";

    public static IEndpointRouteBuilder MapMenuEndpoints(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var menus = api.MapGroup("/menus").WithTags("Menus");

        menus.MapGet("/", ListAsync).RequireTenant()
            .WithName("ListMenus").WithSummary("Menus by status (draft or archived), sorted by name")
            .Produces<MenuListResponse>().ProducesValidationProblem();
        menus.MapGet("/placements", PlacementsAsync).RequireTenant()
            .WithName("ListItemPlacements").WithSummary("Menus and sections that hold a catalog item (archived menus included)")
            .Produces<ItemPlacementsResponse>().ProducesValidationProblem();
        menus.MapGet("/designs", () => Results.Ok(new DesignListResponse(
                [.. MenuDesigns.All.GroupBy(t => t.Key).Select(g => DesignTemplateResponse.From(MenuDesigns.Latest(g.Key)!))]))).RequireTenant()
            .WithName("ListMenuDesigns").WithSummary("The approved menu designs with their options and colours")
            .Produces<DesignListResponse>();
        menus.MapPost("/", CreateAsync).RequirePermission(Permissions.MenuEdit)
            .WithName("CreateMenu").WithSummary("Create a menu")
            .Produces<MenuDraftResponse>(StatusCodes.Status201Created).ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden);
        menus.MapGet("/{menuId:guid}", GetAsync).RequireTenant()
            .WithName("GetMenu").WithSummary("The whole draft: header, schedule, locations, sections and items in order")
            .Produces<MenuDraftResponse>();

        Change(menus.MapPut("/{menuId:guid}", (Guid menuId, MenuRequest r, MenuService s, CancellationToken ct) => Run(s.UpdateHeaderAsync(menuId, r, ct))),
            "UpdateMenu", "Edit the menu's name and description");
        Change(menus.MapPut("/{menuId:guid}/locations", (Guid menuId, MenuLocationsRequest r, MenuService s, CancellationToken ct) => Run(s.SetLocationsAsync(menuId, r, ct))),
            "SetMenuLocations", "Assign the menu to locations (at most 90; takes effect at the next publish)");
        Change(menus.MapPut("/{menuId:guid}/schedule", (Guid menuId, MenuScheduleRequest r, MenuService s, CancellationToken ct) => Run(s.SetScheduleAsync(menuId, r, ct))),
            "SetMenuSchedule", "Set or clear the schedule (no schedule = always available)");
        Change(menus.MapPut("/{menuId:guid}/design", (Guid menuId, MenuDesignRequest r, MenuService s, CancellationToken ct) => Run(s.SetDesignAsync(menuId, r, ct))),
            "SetMenuDesign", "Choose an approved design, or null for the standard look (takes effect at the next publish)");
        Change(menus.MapPost("/{menuId:guid}/archive", (Guid menuId, DraftVersionRequest r, MenuService s, CancellationToken ct) => Run(s.SetStatusAsync(menuId, r?.DraftVersion, MenuStatus.Archived, ct))),
            "ArchiveMenu", "Archive a menu that isn't live (read-only until restored)");
        Change(menus.MapPost("/{menuId:guid}/restore", (Guid menuId, DraftVersionRequest r, MenuService s, CancellationToken ct) => Run(s.SetStatusAsync(menuId, r?.DraftVersion, MenuStatus.Draft, ct))),
            "RestoreMenu", "Restore an archived menu");

        Change(menus.MapPost("/{menuId:guid}/sections", (Guid menuId, SectionRequest r, MenuService s, CancellationToken ct) => Run(s.AddSectionAsync(menuId, r, ct))),
            "AddMenuSection", "Add a section (last, first, or after another section)");
        Change(menus.MapPut("/{menuId:guid}/sections/{sectionId:guid}", (Guid menuId, Guid sectionId, SectionRequest r, MenuService s, CancellationToken ct) => Run(s.UpdateSectionAsync(menuId, sectionId, r, ct))),
            "UpdateMenuSection", "Edit a section");
        Change(menus.MapDelete("/{menuId:guid}/sections/{sectionId:guid}", (Guid menuId, Guid sectionId, long? draftVersion, MenuService s, CancellationToken ct) => Run(s.RemoveSectionAsync(menuId, sectionId, draftVersion, ct))),
            "RemoveMenuSection", "Remove a section and its placements (?draftVersion=)");
        Change(menus.MapPost("/{menuId:guid}/sections/{sectionId:guid}/move", (Guid menuId, Guid sectionId, MoveSectionRequest r, MenuService s, CancellationToken ct) => Run(s.MoveSectionAsync(menuId, sectionId, r, ct))),
            "MoveMenuSection", "Move a section after another one, or to the top");

        Change(menus.MapPost("/{menuId:guid}/sections/{sectionId:guid}/items", (Guid menuId, Guid sectionId, PlacementRequest r, MenuService s, CancellationToken ct) => Run(s.AddPlacementAsync(menuId, sectionId, r, ct))),
            "AddMenuItem", "Place an active catalog item in a section");
        Change(menus.MapPut("/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}", (Guid menuId, Guid sectionId, Guid itemId, PlacementSettingsRequest r, MenuService s, CancellationToken ct) => Run(s.UpdatePlacementAsync(menuId, sectionId, itemId, r, ct))),
            "UpdateMenuItem", "Edit a placement (per-menu price override, hidden)");
        Change(menus.MapDelete("/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}", (Guid menuId, Guid sectionId, Guid itemId, long? draftVersion, MenuService s, CancellationToken ct) => Run(s.RemovePlacementAsync(menuId, sectionId, itemId, draftVersion, ct))),
            "RemoveMenuItem", "Remove an item from a section (?draftVersion=)");
        Change(menus.MapPost("/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}/move", (Guid menuId, Guid sectionId, Guid itemId, MovePlacementRequest r, MenuService s, CancellationToken ct) => Run(s.MovePlacementAsync(menuId, sectionId, itemId, r, ct))),
            "MoveMenuItem", "Move an item within its section or to another section");
        menus.MapPut("/{menuId:guid}/sections/{sectionId:guid}/items/{itemId:guid}/sold-out",
                (Guid menuId, Guid sectionId, Guid itemId, SoldOutRequest r, MenuService s, CancellationToken ct) => Run(s.SetSoldOutAsync(menuId, sectionId, itemId, r, ct)))
            .RequirePermission(Permissions.ItemSoldOut)
            .WithName("SetMenuItemSoldOut").WithSummary("Mark an item sold out or available again (visible after the next publish)")
            .Produces<MenuDraftResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    private static void Change(RouteHandlerBuilder route, string name, string summary) =>
        route.RequirePermission(Permissions.MenuEdit).WithName(name).WithSummary(summary)
            .Produces<MenuDraftResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    private static async Task<IResult> ListAsync(string? status, MenuService menus, CancellationToken ct)
    {
        status ??= MenuStatus.Draft;
        if (!MenuStatus.IsValid(status))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["draft or archived."] });
        }

        return Results.Ok(new MenuListResponse([.. (await menus.ListAsync(status, ct)).Select(MenuSummaryResponse.From)]));
    }

    private static async Task<IResult> PlacementsAsync(Guid? itemId, MenuService menus, CancellationToken ct)
    {
        if (itemId is not { } id || id == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["itemId"] = ["Required."] });
        }

        var placements = await menus.PlacementsOfItemAsync(id, ct);
        return Results.Ok(new ItemPlacementsResponse([.. placements.Select(p => new ItemPlacementResponse(
            p.Menu.Id, p.Menu.Name, p.Menu.Status, p.Section.Id, p.Section.Name,
            p.Placement.PriceOverride is { } price ? new MenuPriceResponse(price.Amount, price.Currency) : null,
            p.Placement.Hidden, p.Placement.SoldOut))]));
    }

    private static async Task<IResult> GetAsync(Guid menuId, MenuService menus, CancellationToken ct) =>
        await menus.GetAsync(menuId, ct) is { } draft ? Results.Ok(MenuDraftResponse.From(draft)) : Results.NotFound();

    private static async Task<IResult> CreateAsync(MenuRequest request, MenuService menus, CancellationToken ct)
    {
        var result = await menus.CreateAsync(request, ct);
        return result.Outcome switch
        {
            MenuOutcome.Created => Results.Created($"/api/menus/{result.Value!.Header.Id}", MenuDraftResponse.From(result.Value)),
            MenuOutcome.Forbidden => Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Your access is limited to specific locations. A new menu has no locations yet, so only members without a location limit can create menus."),
            _ => ToHttp(result),
        };
    }

    private static async Task<IResult> Run(Task<MenuResult<MenuDraft>> work) => ToHttp(await work);

    /// <summary>Maps a workflow result to HTTP: 200, 400 (field errors), 403, 404, 409 with <c>code</c> and <c>currentVersion</c>, 503.</summary>
    private static IResult ToHttp(MenuResult<MenuDraft> result) => result.Outcome switch
    {
        MenuOutcome.Ok => Results.Ok(MenuDraftResponse.From(result.Value!)),
        MenuOutcome.NotFound => Results.NotFound(),
        MenuOutcome.Forbidden => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "This menu is assigned to locations outside your access."),
        MenuOutcome.Invalid => Results.ValidationProblem(result.Errors!),
        MenuOutcome.Unavailable => Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "The menu is busy. Nothing was saved; please try again."),
        MenuOutcome.Live => Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "This menu is live. Take it offline before you archive it.",
            extensions: new Dictionary<string, object?> { ["code"] = "menu_live" }),
        MenuOutcome.PublishingInProgress => Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "This menu is being published or changed. Wait for it to finish, then try again.",
            extensions: new Dictionary<string, object?> { ["code"] = "publishing_in_progress" }),
        MenuOutcome.Conflict => Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "This menu was changed by someone else since you opened it. Reload to see the latest version; your unsaved changes stay visible.",
            extensions: new Dictionary<string, object?> { ["code"] = VersionConflictCode, ["currentVersion"] = result.CurrentVersion }),
        _ => throw new InvalidOperationException($"Unhandled outcome {result.Outcome}."),
    };
}
