using System.Globalization;
using System.Text.Json;
using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Tenancy;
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

/// <summary>Body of <c>POST /menus/{id}/rollback</c>: the version to restore and the publication the member saw.</summary>
public sealed record RollbackRequest(long? PublishNumber, long? ExpectedPointerRevision);

/// <summary>Body of <c>POST /menus/{id}/unpublish</c>: the publication the member saw.</summary>
public sealed record UnpublishRequest(long? ExpectedPointerRevision);

/// <summary><c>ItemName</c> (by language) is set for items of an old version that may not be on the menu any more.</summary>
public sealed record PublishErrorResponse(
    string Code, string Message, Guid? ItemId, Guid? LocationId, IReadOnlyDictionary<string, string>? ItemName);

/// <summary>
/// A PUBLISH, ROLLBACK or UNPUBLISH job: COMMITTED once it took effect, LIVE once every affected location's manifest
/// was rebuilt. <c>TargetPublishNumber</c> is the version a ROLLBACK restores.
/// </summary>
public sealed record PublishJobResponse(
    Guid JobId, Guid MenuId, string Type, string Status, long? DraftVersion, long? PublishNumber, int Attempt,
    IReadOnlyList<PublishErrorResponse> Errors, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, long? TargetPublishNumber)
{
    public static PublishJobResponse From(PublishJob job) => new(
        job.Id, job.MenuId, job.Type, job.Status, job.DraftVersion, job.PublishNumber, job.Attempt,
        [.. job.Errors.Select(e => new PublishErrorResponse(e.Code, e.Message, e.ItemId, e.LocationId, e.ItemName))], job.CreatedAt, job.UpdatedAt,
        job.TargetPublishNumber);
}

/// <summary>
/// The menu's publication: <c>status</c> is NOT_PUBLISHED, LIVE or UNPUBLISHED (then <c>publishedAt</c>/<c>publishedBy</c>
/// are the unpublish). Send <c>pointerRevision</c> with a rollback or unpublish; <c>rolledBackTo</c> is the version a
/// rollback restored.
/// </summary>
public sealed record PublicationResponse(
    Guid MenuId, string Status, long? PublishNumber, long? SourceDraftVersion, IReadOnlyList<Guid> LocationIds,
    DateTimeOffset? PublishedAt, Guid? PublishedBy, Guid? ActiveJobId, long? PointerRevision, long? RolledBackTo);

/// <summary>
/// <c>HasPriceConflict</c> (D7-8): the version has an item with sizes and a menu price; if it is restored, guests see the
/// size prices, which the restore confirmation must explain. <c>CanBeRestored</c> is false once an old version was cleaned up (D5-5).
/// </summary>
public sealed record PublishedVersionResponse(
    long PublishNumber, long SourceDraftVersion, IReadOnlyList<Guid> LocationIds, int ItemCount, DateTimeOffset PublishedAt, Guid PublishedBy,
    long? RolledBackTo, bool HasPriceConflict, bool CanBeRestored);

public sealed record PublishedVersionListResponse(IReadOnlyList<PublishedVersionResponse> Versions, string? NextCursor);

/// <summary>
/// What the guest app reads to show the draft (MB-8): <c>Manifest</c> and <c>Snapshot</c> have the published formats
/// (doc 06 §6.1, §6.2). <c>Problems</c> would block a publish.
/// </summary>
public sealed record MenuPreviewResponse(
    Guid TenantId, string SnapshotKey, JsonElement Manifest, JsonElement Snapshot, IReadOnlyList<PublishErrorResponse> Problems);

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
        menus.MapPost("/rollback", RollbackAsync).RequirePermission(Permissions.MenuPublish)
            .WithName("RollBackMenu").WithSummary("Make an earlier published version live again, as a new version (header Idempotency-Key; 202 new job, 200 existing job)")
            .Produces<PublishJobResponse>(StatusCodes.Status202Accepted).Produces<PublishJobResponse>()
            .ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        menus.MapPost("/unpublish", UnpublishAsync).RequirePermission(Permissions.MenuPublish)
            .WithName("UnpublishMenu").WithSummary("Take the menu offline at every location (header Idempotency-Key; 202 new job, 200 existing job)")
            .Produces<PublishJobResponse>(StatusCodes.Status202Accepted).Produces<PublishJobResponse>()
            .ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        menus.MapGet("/publication", PublicationAsync).RequireTenant()
            .WithName("GetMenuPublication").WithSummary("What is published for the menu, and the active job if any")
            .Produces<PublicationResponse>();
        menus.MapGet("/publish-jobs/{jobId:guid}", JobAsync).RequireTenant()
            .WithName("GetPublishJob").WithSummary("A publish job's status and validation errors")
            .Produces<PublishJobResponse>();
        menus.MapGet("/preview", PreviewAsync).RequireTenant()
            .WithName("PreviewMenu")
            .WithSummary("The draft as guests would see it, never stored (?design= an unsaved design, or none; ?options=palette:olive,price:dotted; ?typography=heritage)")
            .Produces<MenuPreviewResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        menus.MapGet("/versions", VersionsAsync).RequireTenant()
            .WithName("ListPublishedVersions").WithSummary("Published versions, newest first (?cursor=)")
            .Produces<PublishedVersionListResponse>().ProducesValidationProblem();
        api.MapQrCodeEndpoints();
        api.MapSuperAdminVersionCleanupEndpoints();
        return api;
    }

    private static async Task<IResult> PublishAsync(
        Guid menuId, [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey, PublishRequest? request, PublishRequestService publishing, CancellationToken ct) =>
        ToHttp(await publishing.RequestAsync(menuId, idempotencyKey, request?.ExpectedDraftVersion, ct));

    private static async Task<IResult> PreviewAsync(
        Guid menuId, string? design, string? options, string? typography, MenuPreview preview, ITenantContext tenant, CancellationToken ct)
    {
        var chosen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var option in (options ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = option.Split(':');
            if (parts.Length != 2 || !chosen.TryAdd(parts[0], parts[1]))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["options"] = ["name:value, separated by commas."] });
            }
        }

        var choice = design is null ? null : new MenuPreview.DesignChoice(design == "none" ? null : design, chosen, typography);
        var (outcome, files) = await preview.BuildAsync(menuId, choice, ct);
        return outcome switch
        {
            MenuPreviewOutcome.Ok => Results.Ok(new MenuPreviewResponse(
                tenant.TenantId!.Value, files!.SnapshotKey, files.Manifest, files.Snapshot,
                [.. files.Problems.Select(e => new PublishErrorResponse(e.Code, e.Message, e.ItemId, e.LocationId, e.ItemName))])),
            MenuPreviewOutcome.NotFound => Results.NotFound(),
            MenuPreviewOutcome.UnknownDesign => Results.ValidationProblem(new Dictionary<string, string[]> { ["design"] = ["Unknown design, option or fonts."] }),
            _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The menu is busy. Please try again."),
        };
    }

    private static async Task<IResult> RollbackAsync(
        Guid menuId, [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey, RollbackRequest? request, PublishRequestService publishing, CancellationToken ct) =>
        ToHttp(await publishing.RequestRollbackAsync(menuId, idempotencyKey, request?.PublishNumber, request?.ExpectedPointerRevision, ct));

    private static async Task<IResult> UnpublishAsync(
        Guid menuId, [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey, UnpublishRequest? request, PublishRequestService publishing, CancellationToken ct) =>
        ToHttp(await publishing.RequestUnpublishAsync(menuId, idempotencyKey, request?.ExpectedPointerRevision, ct));

    private static IResult ToHttp(PublishRequestResult result) => result.Outcome switch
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
            "This business isn't active, so its menus can't be published or changed."),
        PublishRequestOutcome.TenantStatusUnavailable => Problem(StatusCodes.Status503ServiceUnavailable, "tenant_status_unavailable",
            "Publishing is temporarily unavailable. Nothing was changed; please try again."),
        PublishRequestOutcome.VersionConflict => Problem(StatusCodes.Status409Conflict, "version_conflict",
            "This menu was changed since you opened it. Reload to review the latest version before publishing.",
            new() { ["currentVersion"] = result.CurrentVersion }),
        PublishRequestOutcome.InProgress => Problem(StatusCodes.Status409Conflict, "publishing_in_progress",
            "This menu is already being published or changed. Wait for it to finish, then try again.",
            new() { ["activeJobId"] = result.ActiveJobId }),
        PublishRequestOutcome.Unavailable => Problem(StatusCodes.Status503ServiceUnavailable, "publish_busy",
            "The menu is busy. Nothing was changed; please try again."),
        PublishRequestOutcome.VersionNotFound => Problem(StatusCodes.Status404NotFound, "version_not_found",
            "This menu has no published version with that number."),
        PublishRequestOutcome.VersionCleanedUp => Problem(StatusCodes.Status409Conflict, "version_cleaned_up",
            "This version is too old and can't be restored any more."),
        PublishRequestOutcome.PublicationChanged => Problem(StatusCodes.Status409Conflict, "publication_changed",
            "What is live for this menu changed since you opened it. Reload to see the current version first.",
            new() { ["currentPointerRevision"] = result.CurrentRevision }),
        PublishRequestOutcome.NotLive => Problem(StatusCodes.Status409Conflict, "menu_not_live", "This menu isn't live, so there is nothing to take offline."),
        PublishRequestOutcome.AlreadyLive => Problem(StatusCodes.Status409Conflict, "version_already_live", "Guests already see this version."),
        PublishRequestOutcome.BeingArchived => Problem(StatusCodes.Status409Conflict, "menu_being_archived",
            "This menu is being archived. Reload to see its state. If it isn't archived, archive it again or save a change first."),
        _ => throw new InvalidOperationException($"Unhandled outcome {result.Outcome}."),
    };

    private static async Task<IResult> PublicationAsync(Guid menuId, IMenuPublishSourceApi menus, PublishingStore store, CancellationToken ct)
    {
        var read = await menus.ReadHeaderForPublishAsync(menuId, ct);
        var current = await store.GetCurrentAsync(menuId, ct);
        if (read.Outcome == MenuPublishSourceOutcome.NotFound && current is null)
        {
            return Results.NotFound();
        }

        var active = await store.GetActiveJobAsync(menuId, ct) is { Type: not JobTypes.Cleanup } job ? job : null; // a cleanup isn't a job to follow
        return Results.Ok(current is null
            ? new PublicationResponse(menuId, "NOT_PUBLISHED", null, null, [], null, null, active?.JobId, null, null)
            : new PublicationResponse(menuId, current.Status, current.PublishNumber, current.SourceDraftVersion, current.LocationIds,
                current.PublishedAt, current.PublishedBy, active?.JobId, current.PointerRevision, current.RolledBackTo));
    }

    private static async Task<IResult> JobAsync(Guid menuId, Guid jobId, PublishingStore store, CancellationToken ct) =>
        await store.GetJobAsync(menuId, jobId, ct) is { } job ? Results.Ok(PublishJobResponse.From(job)) : Results.NotFound();

    private static async Task<IResult> VersionsAsync(Guid menuId, string? cursor, IMenuPublishSourceApi menus, PublishingStore store, SnapshotStorage snapshots, CancellationToken ct)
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
        var conflicts = await Task.WhenAll(versions.Select(v => HasPriceConflictAsync(v, snapshots, ct)));
        return Results.Ok(new PublishedVersionListResponse(
            [.. versions.Select((v, i) => new PublishedVersionResponse(v.PublishNumber, v.SourceDraftVersion, v.LocationIds, v.ItemCount, v.PublishedAt, v.PublishedBy, v.RolledBackTo, conflicts[i], v.PurgedAt is null))],
            next?.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>Stored with the version since slice 7a; an older version's snapshot is read (a purged one can't be restored).</summary>
    private static async Task<bool> HasPriceConflictAsync(PublishedVersion version, SnapshotStorage snapshots, CancellationToken ct) =>
        version.PurgedAt is null && (version.HasPriceConflict
        ?? (await snapshots.GetAsync(version.SnapshotKey, ct) is { } content && StoredSnapshot.HasPriceConflict(content)));

    private static IResult Problem(int status, string code, string title, Dictionary<string, object?>? extensions = null)
    {
        extensions ??= [];
        extensions["code"] = code;
        return Results.Problem(statusCode: status, title: title, extensions: extensions);
    }
}
