using Amazon.DynamoDBv2.Model;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Audit.Contracts;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Tenancy;
using MenuX.Media.Domain;
using MenuX.Media.Infrastructure;
using Microsoft.Extensions.Options;

namespace MenuX.Media.Application;

/// <summary>What the client sends to start an upload.</summary>
public sealed record UploadRequest(string? ContentType, long? Bytes);

/// <summary>A presigned upload: PUT the file to <see cref="Url"/> with exactly <see cref="Headers"/>, then call complete.</summary>
public sealed record UploadTicket(MediaAsset Asset, string Url, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt);

/// <summary>
/// Media workflows (FR-MEDIA-01…04): presigned upload, confirmation (the asset becomes pending and the
/// processing message is enqueued in the same transaction), listing, deletion and storage usage. Every
/// storage check goes through <see cref="IStorageEntitlement"/>; this class never knows a limit value.
/// </summary>
public sealed class MediaService(
    MediaStore store, IAmazonS3 s3, IOptions<S3Options> s3Options, IOptionsSnapshot<MediaOptions> options,
    IStorageEntitlement entitlement, ITenantContext tenant, IAuditLog audit)
{
    public const string AssetBusyCode = "asset_busy";

    private MediaOptions Options => options.Value;

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Media access needs a tenant context.");

    private string Bucket => s3Options.Value.BucketName(MediaTable.Bucket);

    public Task<MediaAsset?> GetAsync(Guid assetId, CancellationToken ct) => store.GetAsync(assetId, ct);

    public Task<(IReadOnlyList<MediaAsset> Items, string? Cursor)> ListAsync(int limit, string? cursor, CancellationToken ct) =>
        store.ListAsync(limit, cursor, ct);

    /// <summary>Current usage and the plan limit (null = unlimited).</summary>
    public async Task<(StorageUsage Usage, long? LimitBytes)> GetUsageAsync(CancellationToken ct)
    {
        var (usage, _) = await store.GetUsageAsync(ct).ConfigureAwait(false);
        var decision = await entitlement.CheckAsync(usage, 0, ct).ConfigureAwait(false);
        return (usage, decision.LimitBytes);
    }

    public async Task<MediaResult<UploadTicket>> CreateUploadAsync(UploadRequest request, CancellationToken ct)
    {
        var contentType = request?.ContentType?.Trim().ToLowerInvariant();
        if (contentType is null || !Options.AllowedContentTypes.Contains(contentType, StringComparer.Ordinal))
        {
            return MediaResult.Invalid<UploadTicket>("contentType", $"Allowed types: {string.Join(", ", Options.AllowedContentTypes)}.");
        }

        if (request!.Bytes is not long bytes || bytes < 1 || bytes > Options.MaxUploadBytes)
        {
            return MediaResult.Invalid<UploadTicket>("bytes", $"The file size must be 1–{Options.MaxUploadBytes} bytes.");
        }

        var (usage, _) = await store.GetUsageAsync(ct).ConfigureAwait(false);
        if (!(await entitlement.CheckAsync(usage, bytes, ct).ConfigureAwait(false)).Allowed)
        {
            return MediaResult.QuotaExceeded<UploadTicket>();
        }

        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.AddMinutes(Options.UploadUrlMinutes);
        var id = Guid.CreateVersion7();
        var asset = new MediaAsset
        {
            Id = id,
            Status = MediaStatus.AwaitingUpload,
            ContentType = contentType,
            DeclaredBytes = bytes,
            SourceKey = MediaStore.SourceKey(TenantId, id),
            UploadExpiresAt = expiresAt,
            Version = 1,
            CreatedAt = now,
            CreatedBy = tenant.UserId,
            UpdatedAt = now,
        };

        // The item outlives the URL by a day, so a slow upload can still be confirmed; then TTL removes it.
        await store.CreateAsync(asset, expiresAt.AddDays(1), ct).ConfigureAwait(false);
        var url = BrowserUploadUrl(
            S3Presigner.PresignPut(s3, s3Options.Value, MediaTable.Bucket, asset.SourceKey, contentType, expiresAt.UtcDateTime),
            Options.UploadBaseUrl);
        return MediaResult.Created(new UploadTicket(asset, url, new Dictionary<string, string> { ["Content-Type"] = contentType }, expiresAt));
    }

    /// <summary>
    /// Swaps the scheme and host of a presigned URL for <paramref name="baseUrl"/> (local dev proxy), keeping the
    /// signed path and query exactly as presigned. An empty base URL returns the URL unchanged.
    /// </summary>
    public static string BrowserUploadUrl(string presignedUrl, string baseUrl)
    {
        if (string.IsNullOrEmpty(baseUrl))
        {
            return presignedUrl;
        }

        var schemeEnd = presignedUrl.IndexOf("://", StringComparison.Ordinal);
        var pathStart = schemeEnd < 0 ? -1 : presignedUrl.IndexOf('/', schemeEnd + 3);
        if (pathStart < 0)
        {
            throw new InvalidOperationException("Unexpected presigned URL format.");
        }

        return baseUrl.TrimEnd('/') + presignedUrl[pathStart..];
    }

    /// <summary>
    /// Confirms an upload. Idempotent: confirming again (retry, double click, two tabs) returns the asset
    /// without counting its bytes again, because the counter change only commits with the
    /// awaiting → pending transition.
    /// </summary>
    public async Task<MediaResult<MediaAsset>> CompleteUploadAsync(Guid assetId, CancellationToken ct)
    {
        var asset = await store.GetAsync(assetId, ct).ConfigureAwait(false);
        if (asset is null)
        {
            return MediaResult.NotFound<MediaAsset>();
        }

        if (asset.Status != MediaStatus.AwaitingUpload)
        {
            return MediaResult.Accepted(asset);
        }

        GetObjectMetadataResponse head;
        try
        {
            head = await s3.GetObjectMetadataAsync(Bucket, asset.SourceKey, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return MediaResult.Invalid<MediaAsset>("file", "No uploaded file was found. Upload the file first, then confirm.");
        }

        var size = head.ContentLength;
        if (size < 1 || size > Options.MaxUploadBytes)
        {
            await DeleteObjectsAsync(asset.Id, ct).ConfigureAwait(false);
            return MediaResult.Invalid<MediaAsset>("file", $"The file size must be 1–{Options.MaxUploadBytes} bytes.");
        }

        // The signed URL binds the content type; checked again here in case a store doesn't enforce it.
        if (!string.Equals(head.Headers.ContentType, asset.ContentType, StringComparison.OrdinalIgnoreCase))
        {
            await DeleteObjectsAsync(asset.Id, ct).ConfigureAwait(false);
            return MediaResult.Invalid<MediaAsset>("file", $"The file was uploaded as {head.Headers.ContentType}, not {asset.ContentType}.");
        }

        var (usage, _) = await store.GetUsageAsync(ct).ConfigureAwait(false);
        var decision = await entitlement.CheckAsync(usage, size, ct).ConfigureAwait(false);
        if (!decision.Allowed)
        {
            await DeleteObjectsAsync(asset.Id, ct).ConfigureAwait(false);
            return MediaResult.QuotaExceeded<MediaAsset>();
        }

        try
        {
            await store.CompleteUploadAsync(asset, size, decision.LimitBytes - size, ct).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            // A concurrent confirm won; report the state it produced.
            return await store.GetAsync(assetId, ct).ConfigureAwait(false) is { } current
                ? MediaResult.Accepted(current)
                : MediaResult.NotFound<MediaAsset>();
        }
        catch (StorageQuotaExceededException)
        {
            await DeleteObjectsAsync(asset.Id, ct).ConfigureAwait(false);
            return MediaResult.QuotaExceeded<MediaAsset>();
        }

        await audit.RecordAsync(new AuditEntry("media.asset.uploaded", "media_asset", asset.Id.ToString()), ct).ConfigureAwait(false);
        return MediaResult.Accepted(await store.GetAsync(assetId, ct).ConfigureAwait(false) ?? asset);
    }

    /// <summary>
    /// Deletes an asset and its files (FR-MEDIA-02). Assets being processed are refused (409
    /// <c>asset_busy</c>); try again when they are ready or rejected. The item and the usage change commit
    /// first; if deleting the files then fails, reconciliation finds and removes them.
    /// </summary>
    public async Task<MediaResult<MediaAsset>> DeleteAsync(Guid assetId, CancellationToken ct)
    {
        var asset = await store.GetAsync(assetId, ct).ConfigureAwait(false);
        if (asset is null)
        {
            return MediaResult.NotFound<MediaAsset>();
        }

        if (asset.Status is MediaStatus.Pending or MediaStatus.Processing)
        {
            return MediaResult.Conflict<MediaAsset>(AssetBusyCode);
        }

        try
        {
            await store.DeleteAsync(asset, ct).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            return await store.GetAsync(assetId, ct).ConfigureAwait(false) is null
                ? MediaResult.NotFound<MediaAsset>()
                : MediaResult.Conflict<MediaAsset>(AssetBusyCode);
        }

        await DeleteObjectsAsync(asset.Id, ct).ConfigureAwait(false);
        await audit.RecordAsync(new AuditEntry("media.asset.deleted", "media_asset", asset.Id.ToString()), ct).ConfigureAwait(false);
        return MediaResult.Deleted<MediaAsset>();
    }

    private async Task DeleteObjectsAsync(Guid assetId, CancellationToken ct)
    {
        foreach (var prefix in MediaStore.AssetPrefixes(TenantId, assetId))
        {
            while (await S3PrefixPurge.PurgeOnceAsync(s3, Bucket, prefix, cancellationToken: ct).ConfigureAwait(false) > 0)
            {
            }
        }
    }
}
