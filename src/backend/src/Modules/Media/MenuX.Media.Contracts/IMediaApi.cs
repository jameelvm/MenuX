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
}
