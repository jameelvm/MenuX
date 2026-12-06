using MenuX.Catalog.Application;
using MenuX.Catalog.Domain;
using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace MenuX.Catalog.Endpoints;

/// <summary>Modifier-group routes (FR-CAT-03). HTTP concerns only (doc 05 §3a).</summary>
public static class ModifierGroupEndpoints
{
    public static RouteGroupBuilder MapModifierGroupEndpoints(this RouteGroupBuilder catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        catalog.MapGet("/modifier-groups", ListAsync).RequireTenant()
            .WithName("ListModifierGroups").WithSummary("Modifier groups by status, sorted by name")
            .Produces<List<ModifierGroupResponse>>().ProducesValidationProblem();
        catalog.MapGet("/modifier-groups/{groupId:guid}", GetAsync).RequireTenant()
            .WithName("GetModifierGroup").WithSummary("One modifier group")
            .Produces<ModifierGroupResponse>();
        catalog.MapPost("/modifier-groups", CreateAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("CreateModifierGroup").WithSummary("Create a modifier group")
            .Produces<ModifierGroupResponse>(StatusCodes.Status201Created).ProducesValidationProblem();
        catalog.MapPut("/modifier-groups/{groupId:guid}", ReplaceAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("ReplaceModifierGroup").WithSummary("Replace a modifier group (send the version you loaded)")
            .Produces<ModifierGroupResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        catalog.MapPost("/modifier-groups/{groupId:guid}/archive", ArchiveAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("ArchiveModifierGroup").WithSummary("Archive a modifier group")
            .Produces<ModifierGroupResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        catalog.MapPost("/modifier-groups/{groupId:guid}/restore", RestoreAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("RestoreModifierGroup").WithSummary("Restore an archived modifier group")
            .Produces<ModifierGroupResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        return catalog;
    }

    private static async Task<IResult> ListAsync(string? status, ModifierGroupService groups, CancellationToken ct)
    {
        status ??= CatalogStatus.Active;
        if (!CatalogStatus.IsValid(status))
        {
            return CatalogEndpoints.QueryProblem("status", "active or archived.");
        }

        return Results.Ok((await groups.ListAsync(status, ct)).Select(ModifierGroupResponse.From).ToList());
    }

    private static async Task<IResult> GetAsync(Guid groupId, ModifierGroupService groups, CancellationToken ct) =>
        await groups.GetAsync(groupId, ct) is { } group ? Results.Ok(ModifierGroupResponse.From(group)) : Results.NotFound();

    private static async Task<IResult> CreateAsync(ModifierGroupRequest request, ModifierGroupService groups, CancellationToken ct) =>
        CatalogEndpoints.ToHttp(await groups.CreateAsync(request, ct), ModifierGroupResponse.From, r => $"/api/catalog/modifier-groups/{r.Id}");

    private static async Task<IResult> ReplaceAsync(Guid groupId, ModifierGroupRequest request, ModifierGroupService groups, CancellationToken ct) =>
        CatalogEndpoints.ToHttp(await groups.ReplaceAsync(groupId, request, ct), ModifierGroupResponse.From);

    private static async Task<IResult> ArchiveAsync(Guid groupId, VersionRequest request, ModifierGroupService groups, CancellationToken ct) =>
        CatalogEndpoints.ToHttp(await groups.SetStatusAsync(groupId, request?.Version, CatalogStatus.Archived, ct), ModifierGroupResponse.From);

    private static async Task<IResult> RestoreAsync(Guid groupId, VersionRequest request, ModifierGroupService groups, CancellationToken ct) =>
        CatalogEndpoints.ToHttp(await groups.SetStatusAsync(groupId, request?.Version, CatalogStatus.Active, ct), ModifierGroupResponse.From);
}
