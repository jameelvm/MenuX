using MenuX.Media.Contracts;
using MenuX.Media.Domain;
using MenuX.Media.Infrastructure;

namespace MenuX.Media.Application;

/// <summary>Media public API for other modules (doc 05 §3), within the current tenant.</summary>
internal sealed class MediaApi(MediaStore store) : IMediaApi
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
}
