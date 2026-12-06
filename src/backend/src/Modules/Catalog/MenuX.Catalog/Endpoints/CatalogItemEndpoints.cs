using MenuX.Catalog.Application;
using MenuX.Catalog.Domain;
using MenuX.Catalog.Infrastructure;
using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace MenuX.Catalog.Endpoints;

/// <summary>Catalog item routes (FR-CAT-01, 02, 04–09). HTTP concerns only (doc 05 §3a).</summary>
public static class CatalogItemEndpoints
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    public static RouteGroupBuilder MapCatalogItemEndpoints(this RouteGroupBuilder catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        catalog.MapGet("/items", ListAsync).RequireTenant()
            .WithName("ListCatalogItems").WithSummary("Items by status, sorted by name; paged with an opaque cursor")
            .Produces<ItemPageResponse>().ProducesValidationProblem();
        catalog.MapGet("/items/{itemId:guid}", GetAsync).RequireTenant()
            .WithName("GetCatalogItem").WithSummary("One catalog item")
            .Produces<ItemResponse>();
        catalog.MapPost("/items", CreateAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("CreateCatalogItem").WithSummary("Create an item")
            .Produces<ItemResponse>(StatusCodes.Status201Created).ProducesValidationProblem();
        catalog.MapPut("/items/{itemId:guid}", ReplaceAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("ReplaceCatalogItem").WithSummary("Replace an item's content (send the version you loaded)")
            .Produces<ItemResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        catalog.MapPost("/items/{itemId:guid}/archive", ArchiveAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("ArchiveCatalogItem").WithSummary("Archive an item (kept for menus that reference it)")
            .Produces<ItemResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        catalog.MapPost("/items/{itemId:guid}/restore", RestoreAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("RestoreCatalogItem").WithSummary("Restore an archived item")
            .Produces<ItemResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        return catalog;
    }

    private static async Task<IResult> ListAsync(string? status, int? limit, string? cursor, CatalogItemService items, CancellationToken ct)
    {
        status ??= CatalogStatus.Active;
        var size = limit ?? DefaultPageSize;
        if (!CatalogStatus.IsValid(status) || size is < 1 or > MaxPageSize)
        {
            return CatalogEndpoints.QueryProblem("query", $"status: active or archived; limit: 1–{MaxPageSize}.");
        }

        try
        {
            var (page, next) = await items.ListAsync(status, size, cursor, ct);
            return Results.Ok(new ItemPageResponse([.. page.Select(ItemResponse.From)], next));
        }
        catch (InvalidCursorException)
        {
            return CatalogEndpoints.QueryProblem("cursor", "Invalid cursor; start again from the first page.");
        }
    }

    private static async Task<IResult> GetAsync(Guid itemId, CatalogItemService items, CancellationToken ct) =>
        await items.GetAsync(itemId, ct) is { } item ? Results.Ok(ItemResponse.From(item)) : Results.NotFound();

    private static async Task<IResult> CreateAsync(ItemRequest request, CatalogItemService items, CancellationToken ct) =>
        CatalogEndpoints.ToHttp(await items.CreateAsync(request, ct), ItemResponse.From, r => $"/api/catalog/items/{r.Id}");

    private static async Task<IResult> ReplaceAsync(Guid itemId, ItemRequest request, CatalogItemService items, CancellationToken ct) =>
        CatalogEndpoints.ToHttp(await items.ReplaceAsync(itemId, request, ct), ItemResponse.From);

    private static async Task<IResult> ArchiveAsync(Guid itemId, VersionRequest request, CatalogItemService items, CancellationToken ct) =>
        CatalogEndpoints.ToHttp(await items.SetStatusAsync(itemId, request?.Version, CatalogStatus.Archived, ct), ItemResponse.From);

    private static async Task<IResult> RestoreAsync(Guid itemId, VersionRequest request, CatalogItemService items, CancellationToken ct) =>
        CatalogEndpoints.ToHttp(await items.SetStatusAsync(itemId, request?.Version, CatalogStatus.Active, ct), ItemResponse.From);
}
