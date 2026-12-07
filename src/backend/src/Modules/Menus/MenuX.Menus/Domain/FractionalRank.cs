namespace MenuX.Menus.Domain;

/// <summary>
/// Fractional ranks for drag-and-drop ordering (doc 07 §3.2 M4): moving an entry rewrites only that entry.
/// A rank is a non-empty string of base-62 digits (<c>0-9A-Za-z</c>, in ordinal order) that never ends in
/// <c>0</c>, so there is always room before it. Ranks compare with <see cref="StringComparer.Ordinal"/>.
/// </summary>
public static class FractionalRank
{
    private const string Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>A rank strictly between <paramref name="before"/> and <paramref name="after"/> (either may be null: list start/end).</summary>
    public static string Between(string? before, string? after)
    {
        var a = before ?? string.Empty;
        if (a.Length > 0)
        {
            Validate(a);
        }

        if (after is not null)
        {
            Validate(after);
            if (string.CompareOrdinal(a, after) >= 0)
            {
                throw new ArgumentException($"'{before}' must sort before '{after}'.", nameof(after));
            }
        }

        return Midpoint(a, after);
    }

    public static bool IsValid(string? rank) =>
        !string.IsNullOrEmpty(rank) && rank[^1] != '0' && rank.All(c => Digits.Contains(c, StringComparison.Ordinal));

    private static void Validate(string rank)
    {
        if (!IsValid(rank))
        {
            throw new ArgumentException($"Invalid rank '{rank}'.", nameof(rank));
        }
    }

    // a < b; a may be "" (start), b null (end). Digits past the end of a count as 0.
    private static string Midpoint(string a, string? b)
    {
        if (b is not null)
        {
            var n = 0;
            while (n < b.Length && (n < a.Length ? a[n] : '0') == b[n])
            {
                n++;
            }

            if (n > 0)
            {
                return b[..n] + Midpoint(n < a.Length ? a[n..] : string.Empty, b[n..]);
            }
        }

        var low = a.Length > 0 ? Digits.IndexOf(a[0], StringComparison.Ordinal) : 0;
        var high = b is not null ? Digits.IndexOf(b[0], StringComparison.Ordinal) : Digits.Length;
        if (high - low > 1)
        {
            return Digits[(low + high) / 2].ToString();
        }

        // Adjacent first digits: b's first digit alone is between them if b continues; else extend a.
        if (b is not null && b.Length > 1)
        {
            return b[..1];
        }

        return Digits[low] + Midpoint(a.Length > 0 ? a[1..] : string.Empty, null);
    }
}
