using System.Globalization;
using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Web;
using MenuX.Menus.Contracts;
using MenuX.Publishing.Application;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace MenuX.Publishing.Endpoints;

/// <summary>Body of <c>POST /menus/{id}/publish</c>.</summary>
public sealed record PublishRequest(long? ExpectedDraftVersion);

public sealed record PublishErrorResponse(string Code, string Message, Guid? ItemId, Guid? LocationId);

/// <summary>A publish job: COMMITTED once it is the published version, LIVE once every affected location's manifest was rebuilt.</summary>
public sealed record PublishJobResponse(
    Guid JobId, Guid MenuId, string Type, string Status, long? DraftVersion, long? PublishNumber, int Attempt,
    IReadOnlyList<PublishErrorResponse> Errors, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static PublishJobResponse From(PublishJob job) => new(
        job.Id, job.MenuId, job.Type, job.Status, job.DraftVersion, job.PublishNumber, job.Attempt,
        [.. job.Errors.Select(e => new PublishErrorResponse(e.Code, e.Message, e.ItemId, e.LocationId))], job.CreatedAt, job.UpdatedAt);
}

/// <summary>The menu's publication: <c>status</c> is NOT_PUBLISHED, LIVE or UNPUBLISHED.</summary>
public sealed record PublicationResponse(
    Guid MenuId, string Status, long? PublishNumber, long? SourceDraftVersion, IReadOnlyList<Guid> LocationIds,
    DateTimeOffset? PublishedAt, Guid? PublishedBy, Guid? ActiveJobId);

public sealed record PublishedVersionResponse(
    long PublishNumber, long SourceDraftVersion, IReadOnlyList<Guid> LocationIds, int ItemCount, DateTimeOffset PublishedAt, Guid PublishedBy);

public sealed record PublishedVersionListResponse(IReadOnlyList<PublishedVersionResponse> Versions, string? NextCursor);

/// <summary>
/// Publishing HTTP API (doc 04 §4.1; ADR-10). Requests need <c>menu.publish</c>; reads need a selected tenant
/// (reads are not restricted by location scope, D5-8). Production publishing stays off until the product owner enables it (D5-17).
/// </summary>
public static class PublishingEndpoints
{
    public const string IdempotencyHeader = "Idempotency-Key";
    public const string VersionsPageSize = "20";

    public static IEndpointRouteBuilder MapPublishingEndpoints(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var menus = api.MapGroup("/menus/{menuId:guid}").WithTags("Publishing");

        menus.MapPost("/publish", PublishAsync).RequirePermission(Permissions.MenuPublish)
            .WithName("PublishMenu").WithSummary("Request a publish of the draft (header Idempotency-Key; 202 new job, 200 existing job)")
            .Produces<PublishJobResponse>(StatusCodes.Status202Accepted).Produces<PublishJobResponse>()
            .ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        menus.MapGet("/publication", PublicationAsync).RequireTenant()
            .WithName("GetMenuPublication").WithSummary("What is published for the menu, and the active job if any")
            .Produces<PublicationResponse>();
        menus.MapGet("/publish-jobs/{jobId:guid}", JobAsync).RequireTenant()
            .WithName("GetPublishJob").WithSummary("A publish job's status and validation errors")
            .Produces<PublishJobResponse>();
        menus.MapGet("/versions", VersionsAsync).RequireTenant()
            .WithName("ListPublishedVersions").WithSummary("Published versions, newest first (?cursor=)")
            .Produces<PublishedVersionListResponse>().ProducesValidationProblem();
        return api;
    }

    private static async Task<IResult> PublishAsync(
        Guid menuId, [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey, PublishRequest? request, PublishRequestService publishing, CancellationToken ct)
    {
        var result = await publishing.RequestAsync(menuId, idempotencyKey, request?.ExpectedDraftVersion, ct);
        return result.Outcome switch
        {
            PublishRequestOutcome.Accepted => Results.Json(PublishJobResponse.From(result.Job!), statusCode: StatusCodes.Status202Accepted),
            PublishRequestOutcome.Existing => Results.Ok(PublishJobResponse.From(result.Job!)),
            PublishRequestOutcome.Invalid => Results.ValidationProblem(result.Errors!),
            PublishRequestOutcome.KeyReused => Problem(StatusCodes.Status422UnprocessableEntity, "idempotency_key_reused",
                "This Idempotency-Key was already used for a different request. Use a new key."),
            PublishRequestOutcome.NotFound => Results.NotFound(),
            PublishRequestOutcome.Forbidden => Results.Problem(statusCode: StatusCodes.Status403Forbidden,
                title: "This menu is, or would be, offered at locations outside your access."),
            PublishRequestOutcome.TenantNotActive => Problem(StatusCodes.Status403Forbidden, "tenant_not_active",
                "This business isn't active, so menus can't be published."),
            PublishRequestOutcome.TenantStatusUnavailable => Problem(StatusCodes.Status503ServiceUnavailable, "tenant_status_unavailable",
                "Publishing is temporarily unavailable. Nothing was published; please try again."),
            PublishRequestOutcome.VersionConflict => Problem(StatusCodes.Status409Conflict, "version_conflict",
                "This menu was changed since you opened it. Reload to review the latest version before publishing.",
                new() { ["currentVersion"] = result.CurrentVersion }),
            PublishRequestOutcome.InProgress => Problem(StatusCodes.Status409Conflict, "publishing_in_progress",
                "This menu is already being published or changed. Wait for it to finish, then try again.",
                new() { ["activeJobId"] = result.ActiveJobId }),
            PublishRequestOutcome.Unavailable => Problem(StatusCodes.Status503ServiceUnavailable, "publish_busy",
                "The menu is busy. Nothing was published; please try again."),
            _ => throw new InvalidOperationException($"Unhandled outcome {result.Outcome}."),
        };
    }

    private static async Task<IResult> PublicationAsync(Guid menuId, IMenuPublishSourceApi menus, PublishingStore store, CancellationToken ct)
    {
        var read = await menus.ReadHeaderForPublishAsync(menuId, ct);
        var current = await store.GetCurrentAsync(menuId, ct);
        if (read.Outcome == MenuPublishSourceOutcome.NotFound && current is null)
        {
            return Results.NotFound();
        }

        var active = await store.GetActiveJobAsync(menuId, ct);
        return Results.Ok(current is null
            ? new PublicationResponse(menuId, "NOT_PUBLISHED", null, null, [], null, null, active?.JobId)
            : new PublicationResponse(menuId, current.Status, current.PublishNumber, current.SourceDraftVersion, current.LocationIds,
                current.PublishedAt, current.PublishedBy, active?.JobId));
    }

    private static async Task<IResult> JobAsync(Guid menuId, Guid jobId, PublishingStore store, CancellationToken ct) =>
        await store.GetJobAsync(menuId, jobId, ct) is { } job ? Results.Ok(PublishJobResponse.From(job)) : Results.NotFound();

    private static async Task<IResult> VersionsAsync(Guid menuId, string? cursor, IMenuPublishSourceApi menus, PublishingStore store, CancellationToken ct)
    {
        // Like the publication read: an unknown (or another tenant's) menu is 404, not an empty list.
        if ((await menus.ReadHeaderForPublishAsync(menuId, ct)).Outcome == MenuPublishSourceOutcome.NotFound
            && await store.GetCurrentAsync(menuId, ct) is null)
        {
            return Results.NotFound();
        }

        long? before = null;
        if (cursor is not null)
        {
            if (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["cursor"] = ["Invalid cursor."] });
            }

            before = parsed;
        }

        var (versions, next) = await store.ListVersionsAsync(menuId, before, int.Parse(VersionsPageSize, CultureInfo.InvariantCulture), ct);
        return Results.Ok(new PublishedVersionListResponse(
            [.. versions.Select(v => new PublishedVersionResponse(v.PublishNumber, v.SourceDraftVersion, v.LocationIds, v.ItemCount, v.PublishedAt, v.PublishedBy))],
            next?.ToString(CultureInfo.InvariantCulture)));
    }

    private static IResult Problem(int status, string code, string title, Dictionary<string, object?>? extensions = null)
    {
        extensions ??= [];
        extensions["code"] = code;
        return Results.Problem(statusCode: status, title: title, extensions: extensions);
    }
}
