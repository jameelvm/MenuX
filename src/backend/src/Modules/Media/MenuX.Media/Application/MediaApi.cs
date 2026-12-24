using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Tenancy;
using MenuX.Media.Contracts;
using MenuX.Media.Domain;
using MenuX.Media.Infrastructure;
using Microsoft.Extensions.Options;

namespace MenuX.Media.Application;

/// <summary>Media public API for other modules (doc 05 §3), within the current tenant.</summary>
internal sealed class MediaApi(MediaStore store, IAmazonS3 s3, IOptions<S3Options> s3Options, ITenantContext tenant) : IMediaApi
{
    public async Task<IReadOnlyList<Guid>> UnavailableImagesAsync(IReadOnlyCollection<Guid> assetIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        if (assetIds.Count == 0)
        {
            return [];
        }

        // Keys are built from the current tenant only, so another tenant's ID is simply not found.
        var found = await store.GetManyAsync(assetIds, cancellationToken).ConfigureAwait(false);
        return [.. assetIds.Distinct().Where(id => !found.TryGetValue(id, out var a) || a.Status != MediaStatus.Ready)];
    }

    public async Task<IReadOnlyList<PublishImage>> GetReadyImagesAsync(IReadOnlyCollection<Guid> assetIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        if (assetIds.Count == 0)
        {
            return [];
        }

        var found = await store.GetManyAsync(assetIds, cancellationToken, strict: true).ConfigureAwait(false);
        return [.. found.Values
            .Where(a => a.Status == MediaStatus.Ready && a.Renditions.Count > 0)
            .Select(a => new PublishImage(a.Id, [.. a.Renditions.OrderBy(r => r.Width).Select(r => new PublishRendition(r.Width, r.Height, r.Key))]))];
    }

    public async Task<byte[]?> ReadRenditionAsync(Guid assetId, string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("Media access needs a tenant context.");
        if (!key.StartsWith(MediaStore.ProcessedPrefix(tenantId, assetId), StringComparison.Ordinal))
        {
            return null; // another tenant's, another asset's, or an original
        }

        try
        {
            using var response = await s3.GetObjectAsync(
                new GetObjectRequest { BucketName = s3Options.Value.BucketName(MediaTable.Bucket), Key = key }, cancellationToken).ConfigureAwait(false);
            using var content = new MemoryStream();
            await response.ResponseStream.CopyToAsync(content, cancellationToken).ConfigureAwait(false);
            return content.ToArray();
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound && e.ErrorCode != "NoSuchBucket")
        {
            return null;
        }
    }
}
