using MenuX.Media.Contracts;
using MenuX.Media.Domain;
using MenuX.Media.Infrastructure;

namespace MenuX.Media.Application;

/// <summary>Media public API for other modules (doc 05 §3), within the current tenant.</summary>
internal sealed class MediaApi(MediaStore store) : IMediaApi
{
    public async Task<IReadOnlyList<Guid>> UnusableAssetsAsync(IReadOnlyCollection<Guid> assetIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        var found = await store.GetManyAsync(assetIds, cancellationToken).ConfigureAwait(false);
        return [.. assetIds.Distinct().Where(id => !found.TryGetValue(id, out var a)
            || a.Status is MediaStatus.Rejected or MediaStatus.AwaitingUpload)];
    }
}
