using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Storage;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Infrastructure;

/// <summary>
/// The public copies of published photos (D7-10) in the public data bucket:
/// <c>data/t/{tenantId}/photos/{assetId}/{size}.webp</c>. The address comes from the rendition key in the snapshot, so
/// the guest app can derive it and the snapshot format doesn't change.
/// </summary>
public sealed class PhotoStorage(IAmazonS3 s3, IOptions<S3Options> options)
{
    public const string ContentType = "image/webp";

    /// <summary>[D] A copy never changes; one day limits how long a removed photo stays in caches.</summary>
    public const string CacheControl = "public, max-age=86400";

    private string BucketName => options.Value.BucketName(PublishingTable.PublicDataBucket);

    public static string TenantPrefix(Guid tenantId) => SnapshotStorage.TenantPrefix(tenantId) + "photos/";

    public static string Key(Guid tenantId, Guid assetId, string renditionKey)
    {
        ArgumentNullException.ThrowIfNull(renditionKey);
        return $"{TenantPrefix(tenantId)}{assetId:D}/{renditionKey[(renditionKey.LastIndexOf('/') + 1)..]}";
    }

    /// <summary>The keys of every copy of the tenant.</summary>
    public async Task<IReadOnlySet<string>> ListAsync(Guid tenantId, CancellationToken ct)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var request = new ListObjectsV2Request { BucketName = BucketName, Prefix = TenantPrefix(tenantId) };
        ListObjectsV2Response page;
        do
        {
            page = await s3.ListObjectsV2Async(request, ct).ConfigureAwait(false);
            keys.UnionWith((page.S3Objects ?? []).Select(o => o.Key));
            request.ContinuationToken = page.NextContinuationToken;
        }
        while (page.IsTruncated == true);

        return keys;
    }

    public async Task PutAsync(string key, byte[] content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            using var body = new MemoryStream(content, writable: false);
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = BucketName,
                Key = key,
                InputStream = body,
                ContentType = ContentType,
                IfNoneMatch = "*",
                Headers = { CacheControl = CacheControl },
            }, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
        {
            // Another build copied the same photo at the same moment.
        }
    }

    /// <summary>Removes every version of the copies of one asset, or of the whole tenant.</summary>
    public async Task RemoveAsync(Guid tenantId, Guid? assetId, CancellationToken ct)
    {
        var prefix = assetId is Guid asset ? $"{TenantPrefix(tenantId)}{asset:D}/" : TenantPrefix(tenantId);
        while (await S3PrefixPurge.PurgeOnceAsync(s3, BucketName, prefix, cancellationToken: ct).ConfigureAwait(false) > 0)
        {
        }
    }

    /// <summary>The asset ID in a copy's key; null for anything else.</summary>
    public static Guid? AssetId(Guid tenantId, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var prefix = TenantPrefix(tenantId);
        return key.StartsWith(prefix, StringComparison.Ordinal) && key.IndexOf('/', prefix.Length) is var end and > 0
            && Guid.TryParse(key.AsSpan(prefix.Length, end - prefix.Length), out var id) ? id : null;
    }
}
