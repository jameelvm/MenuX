using System.Globalization;
using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Storage;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Infrastructure;

public enum ManifestPutOutcome
{
    Written,

    /// <summary><c>412</c>, <c>409</c> or <c>404</c>: the object isn't the one this build started from. Nothing was written by this call.</summary>
    Changed,

    /// <summary>Timeout, network or server error: the write may or may not have taken effect.</summary>
    Unknown,
}

public sealed record ManifestPut(ManifestPutOutcome Outcome, string? ETag = null, Exception? Error = null);

/// <summary>
/// The public <c>manifest.json</c> files (doc 04 §4.1; D5-9). Every write is conditional on the object the build
/// started from: that is the fence against stale builders. There is deliberately no unconditional write.
/// </summary>
public sealed class ManifestStorage(IAmazonS3 s3, IOptions<S3Options> options)
{
    public const string ContentType = "application/json";

    /// <summary>Guests see a change within about 30 seconds (PUB-12).</summary>
    public const string CacheControl = "public, max-age=30";

    public const string GenerationMetadata = "generation";

    /// <summary>Bound of one S3 call, below the build lease.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    public static string LocationPrefix(Guid tenantId, Guid locationId) =>
        $"{SnapshotStorage.TenantPrefix(tenantId)}locations/{locationId:D}/";

    public static string Key(Guid tenantId, Guid locationId) => LocationPrefix(tenantId, locationId) + "manifest.json";

    private string BucketName => options.Value.BucketName(PublishingTable.PublicDataBucket);

    /// <summary>The stored manifest's ETag, or null if there is none.</summary>
    public async Task<string?> GetETagAsync(Guid tenantId, Guid locationId, CancellationToken ct)
    {
        using var bounded = Bounded(ct);
        try
        {
            var head = await s3.GetObjectMetadataAsync(
                new GetObjectMetadataRequest { BucketName = BucketName, Key = Key(tenantId, locationId) }, bounded.Token).ConfigureAwait(false);
            return head.ETag;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound && e.ErrorCode != "NoSuchBucket")
        {
            return null;
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("S3 did not answer in time.", e);
        }
    }

    /// <summary><c>PutObject</c> with <c>If-Match: expected</c>, or <c>If-None-Match: *</c> when the object was absent.</summary>
    public async Task<ManifestPut> PutAsync(Guid tenantId, Guid locationId, long generation, byte[] content, string? expectedETag, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var body = new MemoryStream(content, writable: false);
        var request = new PutObjectRequest
        {
            BucketName = BucketName,
            Key = Key(tenantId, locationId),
            InputStream = body,
            ContentType = ContentType,
            Headers = { CacheControl = CacheControl },
        };
        request.Metadata[GenerationMetadata] = generation.ToString(CultureInfo.InvariantCulture);
        if (expectedETag is null)
        {
            request.IfNoneMatch = "*";
        }
        else
        {
            request.IfMatch = expectedETag;
        }

        using var bounded = Bounded(ct);
        try
        {
            var response = await s3.PutObjectAsync(request, bounded.Token).ConfigureAwait(false);
            return new(ManifestPutOutcome.Written, response.ETag);
        }
        catch (AmazonS3Exception e) when (
            e.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict
            || (e.StatusCode == HttpStatusCode.NotFound && e.ErrorCode != "NoSuchBucket"))
        {
            return new(ManifestPutOutcome.Changed, Error: e);
        }
        catch (Exception e) when (
            e is AmazonServiceException or AmazonClientException or HttpRequestException or IOException
            || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new(ManifestPutOutcome.Unknown, Error: e);
        }
    }

    /// <summary>
    /// Removes every version of the location's public files, for a tenant that is being or was deleted: undoes a
    /// write that landed after the purge. Versions are deleted, so no delete marker stays behind.
    /// </summary>
    public async Task RemoveAsync(Guid tenantId, Guid locationId, CancellationToken ct)
    {
        while (await S3PrefixPurge.PurgeOnceAsync(s3, BucketName, LocationPrefix(tenantId, locationId), cancellationToken: ct).ConfigureAwait(false) > 0)
        {
        }
    }

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(CallTimeout);
        return source;
    }
}
