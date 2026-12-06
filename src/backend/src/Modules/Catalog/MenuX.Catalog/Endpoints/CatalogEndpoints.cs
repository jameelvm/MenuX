using MenuX.Catalog.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MenuX.Infrastructure.Web;

namespace MenuX.Catalog.Endpoints;

/// <summary>
/// Catalog HTTP API (doc 05 §3a: Minimal APIs, module-owned routes, endpoints split by feature). The
/// handlers do HTTP work only; workflows live in <see cref="CatalogItemService"/> and
/// <see cref="ModifierGroupService"/>. Reads need a selected tenant; writes need <c>catalog.edit</c>.
/// </summary>
public static class CatalogEndpoints
{
    /// <summary>Problem-details <c>code</c> for a stale version (T9, proposed default).</summary>
    public const string VersionConflictCode = "version_conflict";

    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var catalog = api.MapGroup("/catalog").WithTags("Catalog");
        catalog.MapGet("/settings", GetSettingsAsync).RequireTenant()
            .WithName("GetCatalogSettings").WithSummary("Market pack, currency, languages, allergen and dietary codes for the catalog editor")
            .Produces<CatalogSettingsResponse>();
        catalog.MapCatalogItemEndpoints();
        catalog.MapModifierGroupEndpoints();
        return api;
    }

    private static async Task<IResult> GetSettingsAsync(CatalogProfileProvider profiles, CancellationToken ct)
    {
        var (tenant, pack) = await profiles.GetAsync(ct);
        return Results.Ok(new CatalogSettingsResponse(
            pack.Key, tenant.Currency, pack.CurrencyMinorUnits, tenant.DefaultLanguage, tenant.SupportedLanguages,
            new AllergenSchemeResponse(pack.AllergenScheme, pack.AllergenCodes), pack.DietaryCodes,
            [.. CatalogValidator.HalalStatuses.Order(StringComparer.Ordinal)], pack.ToVerify));
    }

    /// <summary>Maps a workflow result to HTTP: 200/201, 400 (field errors), 404, 409 with <c>code</c> and <c>currentVersion</c>.</summary>
    internal static IResult ToHttp<T, TResponse>(CatalogResult<T> result, Func<T, TResponse> map, Func<TResponse, string>? location = null) =>
        result.Outcome switch
        {
            CatalogOutcome.Ok => Results.Ok(map(result.Value!)),
            CatalogOutcome.Created => Results.Created(location!(map(result.Value!)), map(result.Value!)),
            CatalogOutcome.NotFound => Results.NotFound(),
            CatalogOutcome.Invalid => Results.ValidationProblem(result.Errors!),
            CatalogOutcome.Conflict => Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "This was changed by someone else since you opened it. Reload to see the latest version.",
                extensions: new Dictionary<string, object?> { ["code"] = VersionConflictCode, ["currentVersion"] = result.CurrentVersion }),
            _ => throw new InvalidOperationException($"Unhandled outcome {result.Outcome}."),
        };

    internal static IResult QueryProblem(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
}
