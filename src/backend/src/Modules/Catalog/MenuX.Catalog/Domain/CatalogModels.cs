namespace MenuX.Catalog.Domain;

/// <summary>Item and modifier-group status. Items are archived, never hard-deleted by editors (FR-CAT-01).</summary>
public static class CatalogStatus
{
    public const string Active = "active";
    public const string Archived = "archived";

    public static bool IsValid(string? status) => status is Active or Archived;
}

/// <summary>
/// Extensible price object (U10, approved 2026-12-02): <c>amount</c> in minor units of
/// <c>currency</c> (FR-CAT-07). A unit (e.g. per weight) can be added later without a migration.
/// </summary>
public sealed record Price(long Amount, string Currency);

/// <summary>Text per language, keyed by BCP 47 tag (P14/U5: default + up to 4 more languages).</summary>
public sealed class LocalizedText : Dictionary<string, string>
{
    public LocalizedText()
        : base(StringComparer.Ordinal)
    {
    }

    public LocalizedText(IDictionary<string, string> values)
        : base(values, StringComparer.Ordinal)
    {
    }
}

/// <summary>A size or variant with its own price (FR-CAT-02).</summary>
public sealed record ItemVariant(Guid Id, LocalizedText Name, Price Price, int? Calories);

/// <summary>Catalog item (doc 07 §3.1; FR-CAT-01…09).</summary>
public sealed record CatalogItem
{
    public required Guid Id { get; init; }

    public required LocalizedText Name { get; init; }

    public required LocalizedText Description { get; init; }

    /// <summary>Base price; may be absent when the item has variants (each variant has a price).</summary>
    public Price? Price { get; init; }

    public required IReadOnlyList<ItemVariant> Variants { get; init; }

    public required IReadOnlyList<Guid> ModifierGroupIds { get; init; }

    /// <summary>Canonical allergen codes (FR-CAT-04), shown through the market pack's scheme.</summary>
    public required IReadOnlyList<string> Allergens { get; init; }

    public required IReadOnlyList<string> Dietary { get; init; }

    /// <summary>Optional compliance attributes (FR-CAT-09); rules pending L3.</summary>
    public bool? ContainsPork { get; init; }

    public bool? ContainsAlcohol { get; init; }

    public string? HalalStatus { get; init; }

    /// <summary>Optional calories (FR-CAT-08).</summary>
    public int? Calories { get; init; }

    /// <summary>
    /// Optional image (FR-CAT-01): a Media asset ID. Checked when it is set or changed; afterwards the image
    /// may be deleted in Media, which leaves this reference unresolved (the editor shows "image missing"
    /// and lets the user pick another) without changing the item.
    /// </summary>
    public Guid? ImageAssetId { get; init; }

    public required string Status { get; init; }

    public long Version { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public Guid? CreatedBy { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public Guid? UpdatedBy { get; init; }
}

/// <summary>One choice in a modifier group, with a price change in the same price object.</summary>
public sealed record ModifierOption(Guid Id, LocalizedText Name, Price PriceDelta);

/// <summary>Modifier group, e.g. "Choose a sauce" (FR-CAT-03; doc 07 §3.1).</summary>
public sealed record ModifierGroup
{
    public required Guid Id { get; init; }

    public required LocalizedText Name { get; init; }

    public required IReadOnlyList<ModifierOption> Options { get; init; }

    public required int MinSelections { get; init; }

    public required int MaxSelections { get; init; }

    public required string Status { get; init; }

    public long Version { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public Guid? CreatedBy { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public Guid? UpdatedBy { get; init; }
}
