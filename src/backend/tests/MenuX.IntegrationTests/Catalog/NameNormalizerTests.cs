using MenuX.Catalog.Domain;

namespace MenuX.IntegrationTests.Catalog;

/// <summary>F6 (approved 2026-12-02): Unicode/Arabic-aware name normalization for GSI1 sort keys.</summary>
public sealed class NameNormalizerTests
{
    [Theory]
    [InlineData("Crème Brûlée", "creme brulee")] // diacritics, case
    [InlineData("  Fish   &\tChips ", "fish & chips")] // whitespace collapsed and trimmed
    [InlineData("ＢＵＲＧＥＲ", "burger")] // NFKC: full-width letters
    [InlineData("ﬁlet", "filet")] // NFKC: ligature
    [InlineData("أرز", "ارز")] // alef with hamza above
    [InlineData("إفطار", "افطار")] // alef with hamza below
    [InlineData("آيس كريم", "ايس كريم")] // alef with madda
    [InlineData("مستشفى", "مستشفي")] // alef maqsura → ya
    [InlineData("بقلاوة", "بقلاوه")] // ta marbuta → ha
    [InlineData("شـــاورما", "شاورما")] // tatweel
    [InlineData("كَبَاب", "كباب")] // harakat
    public void Normalizes_names(string input, string expected) => Assert.Equal(expected, NameNormalizer.Normalize(input));

    [Fact]
    public void Truncates_to_100_code_points_without_splitting_surrogate_pairs()
    {
        var name = string.Concat(Enumerable.Repeat("🍔", 150));
        var normalized = NameNormalizer.Normalize(name);
        Assert.Equal(100, normalized.EnumerateRunes().Count());
        Assert.False(char.IsHighSurrogate(normalized[^1]));
    }

    [Fact]
    public void Spelling_variants_of_the_same_Arabic_name_sort_together()
    {
        Assert.Equal(NameNormalizer.Normalize("أرز بالحليب"), NameNormalizer.Normalize("ارز بالحليب"));
        Assert.Equal(NameNormalizer.Normalize("سلطة"), NameNormalizer.Normalize("سلطه"));
    }
}
