namespace MenuX.Media.Contracts;

/// <summary>Media public API (doc 05 §3): used by Catalog to check image references.</summary>
public interface IMediaApi
{
    /// <summary>
    /// Within the current tenant: the IDs among <paramref name="assetIds"/> that can't be used as an image
    /// (missing, rejected, or never uploaded). Assets still being processed count as usable.
    /// </summary>
    Task<IReadOnlyList<Guid>> UnusableAssetsAsync(IReadOnlyCollection<Guid> assetIds, CancellationToken cancellationToken = default);
}
