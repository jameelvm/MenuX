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

    public async Task<IReadOnlyList<PublishCatalogItem>> GetItemsForPublishAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (itemIds.Count == 0)
        {
            return [];
        }

        var items = await store.GetItemsAsync(itemIds, cancellationToken).ConfigureAwait(false);
        var groupIds = items.SelectMany(i => i.ModifierGroupIds).Distinct().ToList();
        var groups = groupIds.Count == 0
            ? new Dictionary<Guid, ModifierGroup>()
            : (await store.GetGroupsAsync(groupIds, cancellationToken).ConfigureAwait(false)).ToDictionary(g => g.Id);
        return [.. items.Select(i => new PublishCatalogItem(
            i.Id, i.Status, i.Name, i.Description,
            ToPrice(i.Price),
            [.. i.Variants.Select(v => new PublishVariant(v.Id, v.Name, ToPrice(v.Price)!, v.Calories))],
            [.. i.ModifierGroupIds.Where(groups.ContainsKey).Select(id => groups[id]).Select(g => new PublishModifierGroup(
                g.Id, g.Name, g.MinSelections, g.MaxSelections, g.Status,
                [.. g.Options.Select(o => new PublishModifierOption(o.Id, o.Name, ToPrice(o.PriceDelta)!))]))],
            i.Allergens, i.Dietary, i.ContainsPork, i.ContainsAlcohol, i.HalalStatus, i.Calories, i.ImageAssetId))];
    }

    private static PublishPrice? ToPrice(Price? price) => price is null ? null : new PublishPrice(price.Amount, price.Currency);
}
