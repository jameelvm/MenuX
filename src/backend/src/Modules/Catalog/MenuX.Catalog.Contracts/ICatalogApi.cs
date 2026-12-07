namespace MenuX.Catalog.Contracts;

/// <summary>
/// Catalog public API for other modules (doc 05 §3). Catalog depends on no menu module: Menu Authoring asks
/// about items by ID; Catalog never learns where items are placed.
/// </summary>
public interface ICatalogApi
{
    /// <summary>
    /// Within the current tenant: the IDs among <paramref name="itemIds"/> that can't be newly placed on a
    /// menu. Only active items can be placed; missing (never existed or another tenant's) and archived items
    /// are unavailable. Items already placed stay placed when they are archived later.
    /// </summary>
    Task<IReadOnlyList<Guid>> UnavailableItemsAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Within the current tenant: the items (active or archived) that currently reference the modifier
    /// group. Used to find the menus affected by <see cref="CatalogEvents.ModifierGroupChanged"/>.
    /// </summary>
    Task<IReadOnlyList<Guid>> ItemsUsingModifierGroupAsync(Guid groupId, CancellationToken cancellationToken = default);
}
