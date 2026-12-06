using MenuX.Catalog.Domain;

namespace MenuX.Catalog.Endpoints;

public sealed record AllergenSchemeResponse(string Key, IReadOnlyList<string> Codes);

public sealed record CatalogSettingsResponse(
    string MarketPack, string Currency, int CurrencyMinorUnits, string DefaultLanguage, IReadOnlyList<string> SupportedLanguages,
    AllergenSchemeResponse AllergenScheme, IReadOnlyList<string> DietaryCodes, IReadOnlyList<string> HalalStatuses, IReadOnlyList<string> ToVerify);

public sealed record PriceResponse(long Amount, string Currency)
{
    internal static PriceResponse From(Price price) => new(price.Amount, price.Currency);
}

public sealed record VariantResponse(Guid Id, IReadOnlyDictionary<string, string> Name, PriceResponse Price, int? Calories);

public sealed record ItemResponse(
    Guid Id, IReadOnlyDictionary<string, string> Name, IReadOnlyDictionary<string, string> Description, PriceResponse? Price,
    IReadOnlyList<VariantResponse> Variants, IReadOnlyList<Guid> ModifierGroupIds, IReadOnlyList<string> Allergens, IReadOnlyList<string> Dietary,
    bool? ContainsPork, bool? ContainsAlcohol, string? HalalStatus, int? Calories, Guid? ImageAssetId, string Status, long Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, Guid? UpdatedBy)
{
    internal static ItemResponse From(CatalogItem i) => new(
        i.Id, i.Name, i.Description, i.Price is { } p ? PriceResponse.From(p) : null,
        [.. i.Variants.Select(v => new VariantResponse(v.Id, v.Name, PriceResponse.From(v.Price), v.Calories))],
        i.ModifierGroupIds, i.Allergens, i.Dietary, i.ContainsPork, i.ContainsAlcohol, i.HalalStatus, i.Calories, i.ImageAssetId, i.Status, i.Version,
        i.CreatedAt, i.UpdatedAt, i.UpdatedBy);
}

public sealed record ItemPageResponse(IReadOnlyList<ItemResponse> Items, string? NextCursor);

public sealed record ModifierOptionResponse(Guid Id, IReadOnlyDictionary<string, string> Name, PriceResponse PriceDelta);

public sealed record ModifierGroupResponse(
    Guid Id, IReadOnlyDictionary<string, string> Name, IReadOnlyList<ModifierOptionResponse> Options, int MinSelections, int MaxSelections,
    string Status, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, Guid? UpdatedBy)
{
    internal static ModifierGroupResponse From(ModifierGroup g) => new(
        g.Id, g.Name, [.. g.Options.Select(o => new ModifierOptionResponse(o.Id, o.Name, PriceResponse.From(o.PriceDelta)))],
        g.MinSelections, g.MaxSelections, g.Status, g.Version, g.CreatedAt, g.UpdatedAt, g.UpdatedBy);
}
