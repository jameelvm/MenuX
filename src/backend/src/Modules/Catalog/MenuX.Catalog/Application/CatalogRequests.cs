using MenuX.Catalog.Domain;
using MenuX.Tenancy.Contracts;

namespace MenuX.Catalog.Application;

public sealed record PriceDto(long? Amount, string? Currency);

public sealed record VariantRequest(Guid? Id, Dictionary<string, string>? Name, PriceDto? Price, int? Calories);

/// <summary>Create or replace an item. <c>Version</c> is required on replace (optimistic concurrency, T9).</summary>
public sealed record ItemRequest(
    Dictionary<string, string>? Name,
    Dictionary<string, string>? Description,
    PriceDto? Price,
    List<VariantRequest>? Variants,
    List<Guid>? ModifierGroupIds,
    List<string>? Allergens,
    List<string>? Dietary,
    bool? ContainsPork,
    bool? ContainsAlcohol,
    string? HalalStatus,
    int? Calories,
    long? Version,
    Guid? ImageAssetId = null);

public sealed record ModifierOptionRequest(Guid? Id, Dictionary<string, string>? Name, PriceDto? PriceDelta);

/// <summary>Create or replace a modifier group. <c>Version</c> is required on replace.</summary>
public sealed record ModifierGroupRequest(
    Dictionary<string, string>? Name, List<ModifierOptionRequest>? Options, int? MinSelections, int? MaxSelections, long? Version);

/// <summary>Archive or restore: the version the editor loaded.</summary>
public sealed record VersionRequest(long? Version);

/// <summary>The validated, normalized content of an item or group (no identity, status or audit fields).</summary>
public sealed record ItemContent(
    LocalizedText Name, LocalizedText Description, Price? Price, IReadOnlyList<ItemVariant> Variants, IReadOnlyList<Guid> ModifierGroupIds,
    IReadOnlyList<string> Allergens, IReadOnlyList<string> Dietary, bool? ContainsPork, bool? ContainsAlcohol, string? HalalStatus, int? Calories,
    Guid? ImageAssetId);

public sealed record ModifierGroupContent(LocalizedText Name, IReadOnlyList<ModifierOption> Options, int MinSelections, int MaxSelections);

/// <summary>
/// Catalog input rules. Limits are [D] (derived from the data model and DynamoDB item size), not
/// product rules; the language and currency rules come from P14/U5 and FR-CAT-07.
/// </summary>
public sealed class CatalogValidator(TenantProfile tenant)
{
    public const int MaxNameLength = 200;
    public const int MaxDescriptionLength = 2000;
    public const int MaxVariants = 20;
    public const int MaxModifierGroupsPerItem = 20;
    public const int MaxOptionsPerGroup = 50;
    public const long MaxAmount = 99_999_999;
    public const int MaxCalories = 10_000;

    /// <summary>[A] Values pending L3 (UAE halal rules); absent = not stated.</summary>
    public static readonly IReadOnlySet<string> HalalStatuses = new HashSet<string>(StringComparer.Ordinal) { "halal", "not_halal" };

    private readonly Dictionary<string, string[]> _errors = new(StringComparer.Ordinal);

    public IDictionary<string, string[]> Errors => _errors;

    public bool IsValid => _errors.Count == 0;

    public ItemContent? Item(ItemRequest? request)
    {
        if (request is null)
        {
            Error("body", "A request body is required.");
            return null;
        }

        var name = Text(request.Name, "name", required: true, MaxNameLength);
        var description = Text(request.Description, "description", required: false, MaxDescriptionLength);
        var price = request.Price is null ? null : Amount(request.Price, "price", allowNegative: false);

        var variants = new List<ItemVariant>();
        var requestedVariants = request.Variants ?? [];
        if (requestedVariants.Count > MaxVariants)
        {
            Error("variants", $"At most {MaxVariants} variants.");
        }

        for (var i = 0; i < Math.Min(requestedVariants.Count, MaxVariants); i++)
        {
            var v = requestedVariants[i];
            var variantName = Text(v?.Name, $"variants[{i}].name", required: true, MaxNameLength);
            var variantPrice = v?.Price is null ? null : Amount(v.Price, $"variants[{i}].price", allowNegative: false);
            if (v?.Price is null)
            {
                Error($"variants[{i}].price", "Each variant needs a price.");
            }

            var calories = Calories(v?.Calories, $"variants[{i}].calories");
            if (variantName is not null && variantPrice is not null)
            {
                variants.Add(new ItemVariant(v!.Id is { } id && id != Guid.Empty ? id : Guid.CreateVersion7(), variantName, variantPrice, calories));
            }
        }

        if (variants.Select(v => v.Id).Distinct().Count() != variants.Count)
        {
            Error("variants", "Variant IDs must be unique.");
        }

        // [D] FR-CAT-02: without variants the item itself needs a price.
        if (request.Price is null && requestedVariants.Count == 0)
        {
            Error("price", "A price is required when the item has no variants.");
        }

        var groups = (request.ModifierGroupIds ?? []).Distinct().ToList();
        if (groups.Count > MaxModifierGroupsPerItem || groups.Contains(Guid.Empty))
        {
            Error("modifierGroupIds", $"Up to {MaxModifierGroupsPerItem} modifier group IDs.");
        }

        var allergens = Codes(request.Allergens, "allergens", CanonicalAllergens.All);
        var dietary = Codes(request.Dietary, "dietary", CanonicalDietaryTags.All);

        string? halal = null;
        if (request.HalalStatus is { } h)
        {
            halal = h.Trim();
            if (!HalalStatuses.Contains(halal))
            {
                Error("halalStatus", "halal or not_halal (rules pending UAE research, L3).");
            }
        }

        var itemCalories = Calories(request.Calories, "calories");
        if (request.ImageAssetId == Guid.Empty)
        {
            Error("imageAssetId", "Leave it out (or null) for no image.");
        }

        return IsValid
            ? new ItemContent(name!, description ?? [], price, variants, groups, allergens, dietary, request.ContainsPork, request.ContainsAlcohol, halal, itemCalories, request.ImageAssetId)
            : null;
    }

    public ModifierGroupContent? Group(ModifierGroupRequest? request)
    {
        if (request is null)
        {
            Error("body", "A request body is required.");
            return null;
        }

        var name = Text(request.Name, "name", required: true, MaxNameLength);
        var requested = request.Options ?? [];
        if (requested.Count is 0 or > MaxOptionsPerGroup)
        {
            Error("options", $"1–{MaxOptionsPerGroup} options.");
        }

        var options = new List<ModifierOption>();
        for (var i = 0; i < Math.Min(requested.Count, MaxOptionsPerGroup); i++)
        {
            var o = requested[i];
            var optionName = Text(o?.Name, $"options[{i}].name", required: true, MaxNameLength);
            var delta = o?.PriceDelta is null ? new Price(0, tenant.Currency) : Amount(o.PriceDelta, $"options[{i}].priceDelta", allowNegative: true);
            if (optionName is not null && delta is not null)
            {
                options.Add(new ModifierOption(o!.Id is { } id && id != Guid.Empty ? id : Guid.CreateVersion7(), optionName, delta));
            }
        }

        if (options.Select(o => o.Id).Distinct().Count() != options.Count)
        {
            Error("options", "Option IDs must be unique.");
        }

        var min = request.MinSelections ?? 0;
        var max = request.MaxSelections ?? 1;
        if (min < 0 || max < 1 || min > max || max > Math.Max(requested.Count, 1))
        {
            Error("maxSelections", "0 ≤ minSelections ≤ maxSelections ≤ number of options, and maxSelections ≥ 1.");
        }

        return IsValid ? new ModifierGroupContent(name!, options, min, max) : null;
    }

    public void Error(string field, string message) => _errors[field] = [message];

    /// <summary>
    /// P14/U5: languages must be among the tenant's supported languages; the default language is
    /// required for names.
    /// </summary>
    private LocalizedText? Text(Dictionary<string, string>? values, string field, bool required, int maxLength)
    {
        var result = new LocalizedText();
        foreach (var (language, text) in values ?? [])
        {
            if (!tenant.SupportedLanguages.Contains(language, StringComparer.Ordinal))
            {
                Error(field, $"Language '{language}' is not one of the business's languages ({string.Join(", ", tenant.SupportedLanguages)}).");
                return null;
            }

            var trimmed = text?.Trim() ?? string.Empty;
            if (trimmed.Length > maxLength)
            {
                Error(field, $"At most {maxLength} characters per language.");
                return null;
            }

            if (trimmed.Length > 0)
            {
                result[language] = trimmed;
            }
        }

        if (required && !result.ContainsKey(tenant.DefaultLanguage))
        {
            Error(field, $"Required in the default language ({tenant.DefaultLanguage}).");
            return null;
        }

        return result;
    }

    /// <summary>FR-CAT-07: one currency per tenant; amounts are whole minor units.</summary>
    private Price? Amount(PriceDto price, string field, bool allowNegative)
    {
        if (price.Amount is not long amount || amount > MaxAmount || amount < (allowNegative ? -MaxAmount : 0))
        {
            Error(field, $"amount: whole minor units, {(allowNegative ? -MaxAmount : 0)}–{MaxAmount}.");
            return null;
        }

        var currency = string.IsNullOrWhiteSpace(price.Currency) ? tenant.Currency : price.Currency.Trim().ToUpperInvariant();
        if (currency != tenant.Currency)
        {
            Error(field, $"currency must be the business's currency ({tenant.Currency}).");
            return null;
        }

        return new Price(amount, currency);
    }

    private List<string> Codes(List<string>? codes, string field, IReadOnlySet<string> allowed)
    {
        var result = (codes ?? []).Select(c => c?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
        var unknown = result.Where(c => !allowed.Contains(c)).ToList();
        if (unknown.Count > 0)
        {
            Error(field, $"Unknown code(s): {string.Join(", ", unknown)}.");
        }

        return result;
    }

    private int? Calories(int? calories, string field)
    {
        if (calories is < 0 or > MaxCalories)
        {
            Error(field, $"0–{MaxCalories}.");
        }

        return calories;
    }
}
