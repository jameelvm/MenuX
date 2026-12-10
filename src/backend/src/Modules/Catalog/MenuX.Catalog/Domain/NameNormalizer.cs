using System.Globalization;
using System.Text;

namespace MenuX.Catalog.Domain;

/// <summary>
/// F6 (approved 2026-12-02): the sort/search form of a name for GSI1 sort keys. Unicode- and
/// Arabic-aware: NFKC, lower case (invariant; an approximation of full case folding), diacritics and
/// Arabic harakat removed, tatweel removed, alef/ya/ta-marbuta variants unified, whitespace collapsed,
/// truncated to 100 code points. Table keys never contain user text (TI-7); only GSI sort keys do.
/// </summary>
public static class NameNormalizer
{
    public const int MaxCodePoints = 100;

    private const char Tatweel = 'ـ';

    public static string Normalize(string name) => Truncate(Fold(name));

    /// <summary>
    /// The same F6 rules without the 100-code-point truncation: used to match search text against whole
    /// names (catalog search, doc 07 C9), so a match late in a long name is not lost.
    /// </summary>
    public static string Fold(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var decomposed = name.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var pendingSpace = false;
        foreach (var c in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark || c == Tatweel)
            {
                // Latin accents and Arabic harakat; hamza above/below on alef also decomposes into a mark.
                continue;
            }

            if (char.IsWhiteSpace(c) || category is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(Unify(c));
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Alef variants → alef; alef maqsura and Farsi yeh → yeh; ta marbuta → heh.</summary>
    private static char Unify(char c) => c switch
    {
        'آ' or 'أ' or 'إ' or 'ٱ' => 'ا',
        'ى' or 'ی' => 'ي',
        'ة' => 'ه',
        _ => c,
    };

    private static string Truncate(string value)
    {
        var builder = new StringBuilder();
        var count = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (count++ == MaxCodePoints)
            {
                break;
            }

            builder.Append(rune.ToString());
        }

        return builder.ToString().TrimEnd();
    }
}
