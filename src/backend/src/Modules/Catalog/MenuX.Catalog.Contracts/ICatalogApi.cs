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

    /// <summary>
    /// Within the current tenant, strongly consistent: the items among <paramref name="itemIds"/> that exist
    /// (active or archived) with their modifier groups resolved, for the publish build (slice 5c; doc 06 §6.1).
    /// Missing IDs (never existed or another tenant's) are absent. Throws if DynamoDB leaves keys unprocessed,
    /// so a throttled read is never reported as a missing item.
    /// </summary>
    Task<IReadOnlyList<PublishCatalogItem>> GetItemsForPublishAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);
}

/// <summary>A price in minor units of <see cref="Currency"/> (U10).</summary>
public sealed record PublishPrice(long Amount, string Currency);

public sealed record PublishVariant(Guid Id, IReadOnlyDictionary<string, string> Name, PublishPrice Price, int? Calories);

public sealed record PublishModifierOption(Guid Id, IReadOnlyDictionary<string, string> Name, PublishPrice PriceDelta);

/// <summary>A modifier group referenced by an item; <see cref="Status"/> is <c>active</c> or <c>archived</c>.</summary>
public sealed record PublishModifierGroup(
    Guid Id, IReadOnlyDictionary<string, string> Name, int MinSelections, int MaxSelections, string Status, IReadOnlyList<PublishModifierOption> Options);

/// <summary>
/// A catalog item for the publish build. <see cref="ModifierGroups"/> lists the groups that exist, in the
/// item's order; a referenced group that no longer exists is left out.
/// </summary>
public sealed record PublishCatalogItem(
    Guid Id,
    string Status,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyDictionary<string, string> Description,
    PublishPrice? Price,
    IReadOnlyList<PublishVariant> Variants,
    IReadOnlyList<PublishModifierGroup> ModifierGroups,
    IReadOnlyList<string> Allergens,
    IReadOnlyList<string> Dietary,
    bool? ContainsPork,
    bool? ContainsAlcohol,
    string? HalalStatus,
    int? Calories,
    Guid? ImageAssetId);
