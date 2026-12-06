namespace MenuX.Tenancy.Contracts;

/// <summary>
/// A market pack (ADR-19, accepted 2026-12-02; F7): everything market-specific lives here, nothing
/// market-specific is hard-coded elsewhere. A tenant's pack is stored in <c>tenancy.tenants.market_pack</c>.
/// </summary>
/// <param name="Key">Stored key, e.g. <c>us-pilot</c>.</param>
/// <param name="CountryCode">ISO 3166-1 alpha-2.</param>
/// <param name="Currency">ISO 4217 default currency (one currency per tenant, FR-CAT-07).</param>
/// <param name="CurrencyMinorUnits">Digits after the decimal point; prices are stored in minor units.</param>
/// <param name="DefaultLanguage">Default content language (BCP 47).</param>
/// <param name="Languages">Languages offered by default; the default language comes first.</param>
/// <param name="AllergenScheme">Display scheme for the canonical allergen codes.</param>
/// <param name="AllergenCodes">Canonical allergen codes the scheme shows (FR-CAT-04).</param>
/// <param name="DietaryCodes">Canonical dietary tags offered by the pack.</param>
/// <param name="ToVerify">Market rules that are not verified yet (legal item L3); shown to the product owner, never enforced silently.</param>
public sealed record MarketPack(
    string Key,
    string CountryCode,
    string Currency,
    int CurrencyMinorUnits,
    string DefaultLanguage,
    IReadOnlyList<string> Languages,
    string AllergenScheme,
    IReadOnlyList<string> AllergenCodes,
    IReadOnlyList<string> DietaryCodes,
    IReadOnlyList<string> ToVerify);

/// <summary>
/// Canonical allergen codes (FR-CAT-04): items store these codes; a pack's scheme decides which are shown
/// and how they are labelled. The set is the union of the FDA nine major allergens [S] and the
/// Codex/GSO-based list for the UAE pack [A] (to verify under L3). Adding a code is a data change, not a
/// migration.
/// </summary>
public static class CanonicalAllergens
{
    public const string Milk = "milk";
    public const string Egg = "egg";
    public const string Fish = "fish";
    public const string CrustaceanShellfish = "crustacean_shellfish";
    public const string TreeNuts = "tree_nuts";
    public const string Peanut = "peanut";
    public const string Wheat = "wheat";
    public const string Soy = "soy";
    public const string Sesame = "sesame";
    public const string GlutenCereals = "gluten_cereals";
    public const string Sulphites = "sulphites";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Milk, Egg, Fish, CrustaceanShellfish, TreeNuts, Peanut, Wheat, Soy, Sesame, GlutenCereals, Sulphites,
    };
}

/// <summary>
/// Canonical dietary tags. [A] Minimal provisional set: no product rule defines the list yet; the
/// product owner confirms or extends it (data change only).
/// </summary>
public static class CanonicalDietaryTags
{
    public const string Vegetarian = "vegetarian";
    public const string Vegan = "vegan";
    public const string GlutenFree = "gluten_free";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal) { Vegetarian, Vegan, GlutenFree };
}

/// <summary>The available market packs: US pilot pack and the UAE skeleton (ADR-19).</summary>
public static class MarketPacks
{
    /// <summary>US pilot pack: USD, en-US, FDA nine major allergens, prices shown before tax [S] ADR-19.</summary>
    public static MarketPack UsPilot { get; } = new(
        "us-pilot", "US", "USD", 2, "en-US", ["en-US"],
        "fda-9",
        [
            CanonicalAllergens.Milk, CanonicalAllergens.Egg, CanonicalAllergens.Fish, CanonicalAllergens.CrustaceanShellfish,
            CanonicalAllergens.TreeNuts, CanonicalAllergens.Peanut, CanonicalAllergens.Wheat, CanonicalAllergens.Soy,
            CanonicalAllergens.Sesame,
        ],
        [CanonicalDietaryTags.Vegetarian, CanonicalDietaryTags.Vegan, CanonicalDietaryTags.GlutenFree],
        ["State/local allergen notice rules where pilot venues operate (L3-US)"]);

    /// <summary>
    /// UAE pack, skeleton (ADR-19): AED (100 fils), ar-AE + en (right-to-left). The allergen scheme is
    /// Codex/GSO-based and <b>to verify</b> (L3-AE), as are halal/pork/alcohol rules and VAT-inclusive display.
    /// </summary>
    public static MarketPack Ae { get; } = new(
        "ae", "AE", "AED", 2, "ar-AE", ["ar-AE", "en"],
        "gso-codex-draft",
        [
            CanonicalAllergens.GlutenCereals, CanonicalAllergens.CrustaceanShellfish, CanonicalAllergens.Egg, CanonicalAllergens.Fish,
            CanonicalAllergens.Peanut, CanonicalAllergens.Soy, CanonicalAllergens.Milk, CanonicalAllergens.TreeNuts,
            CanonicalAllergens.Sesame, CanonicalAllergens.Sulphites,
        ],
        [CanonicalDietaryTags.Vegetarian, CanonicalDietaryTags.Vegan, CanonicalDietaryTags.GlutenFree],
        [
            "GSO allergen list and labels (L3-AE)",
            "Halal, pork and alcohol labelling rules (L3-AE)",
            "VAT-inclusive price display (L3-AE)",
        ]);

    public static IReadOnlyList<MarketPack> All { get; } = [UsPilot, Ae];

    public static bool IsSupportedCountry(string? countryCode) => All.Any(p => p.CountryCode == countryCode);

    public static MarketPack ForCountry(string countryCode) =>
        All.FirstOrDefault(p => p.CountryCode == countryCode)
        ?? throw new ArgumentOutOfRangeException(nameof(countryCode), countryCode, "Unsupported country.");

    /// <summary>The pack with the stored key, or null for an unknown key.</summary>
    public static MarketPack? Find(string? key) => All.FirstOrDefault(p => p.Key == key);
}
