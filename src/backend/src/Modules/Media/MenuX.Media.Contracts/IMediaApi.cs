namespace MenuX.Media.Contracts;

/// <summary>
/// Media public API for other modules (doc 05 §3). Media depends on no other module: callers ask about
/// images by ID; Media never learns who references them, so deleting an image never touches a referrer.
/// </summary>
public interface IMediaApi
{
    /// <summary>
    /// Within the current tenant: the IDs among <paramref name="assetIds"/> that can't be attached as an
    /// image right now. Only images that were processed successfully (<c>ready</c>) are available;
    /// missing (never existed, deleted, or another tenant's), awaiting upload, pending, processing and
    /// rejected images are unavailable.
    /// </summary>
    Task<IReadOnlyList<Guid>> UnavailableImagesAsync(IReadOnlyCollection<Guid> assetIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Within the current tenant, strongly consistent: the images among <paramref name="assetIds"/> that are
    /// <c>ready</c>, with their renditions (keys in the media bucket), for the publish build (slice 5c). Every
    /// other ID (missing, another tenant's, not processed, rejected) is absent. Throws if DynamoDB leaves keys
    /// unprocessed.
    /// </summary>
    Task<IReadOnlyList<PublishImage>> GetReadyImagesAsync(IReadOnlyCollection<Guid> assetIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Within the current tenant: the bytes of one resized photo (WebP), for the public copy of a published photo (D7-10).
    /// Null if the file doesn't exist (deleted), or if <paramref name="key"/> isn't a resized file of this tenant's asset;
    /// originals are never returned. The media bucket itself stays private.
    /// </summary>
    Task<byte[]?> ReadRenditionAsync(Guid assetId, string key, CancellationToken cancellationToken = default);
}

public sealed record PublishRendition(int Width, int Height, string Key);

/// <summary>A ready image; <see cref="Renditions"/> are ordered by width.</summary>
public sealed record PublishImage(Guid AssetId, IReadOnlyList<PublishRendition> Renditions);
