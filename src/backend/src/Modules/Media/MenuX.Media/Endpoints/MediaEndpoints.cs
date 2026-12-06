using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Web;
using MenuX.Media.Application;
using MenuX.Media.Domain;
using MenuX.Media.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace MenuX.Media.Endpoints;

/// <summary>
/// Media HTTP API (doc 05 §3a; FR-MEDIA-01…04). HTTP concerns only; workflows live in
/// <see cref="MediaService"/>. Reads need a selected tenant; uploads and deletes need <c>catalog.edit</c>
/// (images belong to catalog content; there is no separate media permission [D]).
/// </summary>
public static class MediaEndpoints
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var media = api.MapGroup("/media").WithTags("Media");
        media.MapGet("", ListAsync).RequireTenant()
            .WithName("ListMediaAssets").WithSummary("The tenant's images, newest first; paged with an opaque cursor")
            .Produces<MediaPageResponse>().ProducesValidationProblem();
        media.MapGet("/usage", UsageAsync).RequireTenant()
            .WithName("GetMediaUsage").WithSummary("Stored and pending bytes, image count and the plan's storage limit (null = unlimited)")
            .Produces<StorageUsageResponse>();
        media.MapGet("/{assetId:guid}", GetAsync).RequireTenant()
            .WithName("GetMediaAsset").WithSummary("One image with its status and rendition URLs (poll after upload until ready or rejected)")
            .Produces<MediaAssetResponse>();
        media.MapPost("/uploads", CreateUploadAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("CreateMediaUpload").WithSummary("Start an upload: returns a short-lived URL to PUT the file to, with the headers to send")
            .Produces<UploadResponse>(StatusCodes.Status201Created).ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        media.MapPost("/{assetId:guid}/complete", CompleteAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("CompleteMediaUpload").WithSummary("Confirm the file was uploaded; processing starts (idempotent)")
            .Produces<MediaAssetResponse>(StatusCodes.Status202Accepted).ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        media.MapDelete("/{assetId:guid}", DeleteAsync).RequirePermission(Permissions.CatalogEdit)
            .WithName("DeleteMediaAsset").WithSummary("Delete an image and its files (not while it is being processed)")
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status409Conflict);
        return api;
    }

    private static async Task<IResult> ListAsync(int? limit, string? cursor, MediaService media, IOptionsSnapshot<MediaOptions> options, CancellationToken ct)
    {
        var size = limit ?? DefaultPageSize;
        if (size is < 1 or > MaxPageSize)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = [$"1–{MaxPageSize}."] });
        }

        try
        {
            var (page, next) = await media.ListAsync(size, cursor, ct);
            return Results.Ok(new MediaPageResponse([.. page.Select(a => MediaAssetResponse.From(a, options.Value))], next));
        }
        catch (InvalidMediaCursorException)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["cursor"] = ["Invalid cursor; start again from the first page."] });
        }
    }

    private static async Task<IResult> UsageAsync(MediaService media, CancellationToken ct)
    {
        var (usage, limit) = await media.GetUsageAsync(ct);
        return Results.Ok(new StorageUsageResponse(usage.StoredBytes, usage.PendingBytes, usage.AssetCount, limit));
    }

    private static async Task<IResult> GetAsync(Guid assetId, MediaService media, IOptionsSnapshot<MediaOptions> options, CancellationToken ct) =>
        await media.GetAsync(assetId, ct) is { } asset ? Results.Ok(MediaAssetResponse.From(asset, options.Value)) : Results.NotFound();

    private static async Task<IResult> CreateUploadAsync(UploadRequest request, MediaService media, IOptionsSnapshot<MediaOptions> options, CancellationToken ct) =>
        ToHttp(await media.CreateUploadAsync(request, ct), t => new UploadResponse(
            MediaAssetResponse.From(t.Asset, options.Value), t.Url, "PUT", t.Headers, t.ExpiresAt));

    private static async Task<IResult> CompleteAsync(Guid assetId, MediaService media, IOptionsSnapshot<MediaOptions> options, CancellationToken ct) =>
        ToHttp(await media.CompleteUploadAsync(assetId, ct), a => MediaAssetResponse.From(a, options.Value));

    private static async Task<IResult> DeleteAsync(Guid assetId, MediaService media, CancellationToken ct) =>
        ToHttp<MediaAsset, object>(await media.DeleteAsync(assetId, ct), _ => new object());

    private static IResult ToHttp<T, TResponse>(MediaResult<T> result, Func<T, TResponse> map) => result.Outcome switch
    {
        MediaOutcome.Ok => Results.Ok(map(result.Value!)),
        MediaOutcome.Created => Results.Json(map(result.Value!), statusCode: StatusCodes.Status201Created),
        MediaOutcome.Accepted => Results.Json(map(result.Value!), statusCode: StatusCodes.Status202Accepted),
        MediaOutcome.Deleted => Results.NoContent(),
        MediaOutcome.NotFound => Results.NotFound(),
        MediaOutcome.Invalid => Results.ValidationProblem(result.Errors!),
        MediaOutcome.Conflict => Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "This image is still being processed. Try again when it is ready.",
            extensions: new Dictionary<string, object?> { ["code"] = result.Code }),
        MediaOutcome.QuotaExceeded => Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Your plan's storage limit has been reached. Delete images you no longer use.",
            extensions: new Dictionary<string, object?> { ["code"] = result.Code }),
        _ => throw new InvalidOperationException($"Unhandled outcome {result.Outcome}."),
    };
}

public sealed record RenditionResponse(int Width, int Height, string? Url);

public sealed record MediaAssetResponse(
    Guid Id, string Status, string ContentType, long Bytes, int? Width, int? Height, IReadOnlyList<RenditionResponse> Renditions,
    string? RejectReason, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static MediaAssetResponse From(MediaAsset a, MediaOptions options)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(options);
        var baseUrl = options.PublicBaseUrl.TrimEnd('/');
        return new(
            a.Id, a.Status, a.ContentType, a.SourceBytes > 0 ? a.SourceBytes : a.DeclaredBytes, a.Width, a.Height,
            [.. a.Renditions.Select(r => new RenditionResponse(r.Width, r.Height, baseUrl.Length == 0 ? null : $"{baseUrl}/{r.Key}"))],
            a.RejectReason, a.CreatedAt, a.UpdatedAt);
    }
}

public sealed record MediaPageResponse(IReadOnlyList<MediaAssetResponse> Items, string? Cursor);

public sealed record UploadResponse(MediaAssetResponse Asset, string UploadUrl, string Method, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt);

public sealed record StorageUsageResponse(long StoredBytes, long PendingBytes, long AssetCount, long? LimitBytes);
