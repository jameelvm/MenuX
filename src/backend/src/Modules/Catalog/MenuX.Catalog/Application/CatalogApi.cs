using MenuX.Catalog.Contracts;
using MenuX.Catalog.Domain;
using MenuX.Catalog.Infrastructure;

namespace MenuX.Catalog.Application;

/// <summary>Catalog public API for other modules (doc 05 §3), within the current tenant.</summary>
internal sealed class CatalogApi(CatalogStore store) : ICatalogApi
{
    public async Task<IReadOnlyList<Guid>> UnavailableItemsAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (itemIds.Count == 0)
        {
            return [];
        }

        // Keys are built from the current tenant only, so another tenant's ID is simply not found.
        var statuses = await store.ItemStatusesAsync(itemIds, cancellationToken).ConfigureAwait(false);
        return [.. itemIds.Distinct().Where(id => statuses.GetValueOrDefault(id) != CatalogStatus.Active)];
    }

    public Task<IReadOnlyList<Guid>> ItemsUsingModifierGroupAsync(Guid groupId, CancellationToken cancellationToken = default) =>
        store.ItemsUsingGroupAsync(groupId, cancellationToken);
}
