using System.Text.Json;
using System.Text.Json.Serialization;

namespace MenuX.Tenancy.Contracts;

/// <summary>
/// How a location presents its prices (FR-MENU-12, D7-9), stored in <c>tenancy.locations.price_display</c>. Nothing is
/// assumed: <see cref="TaxInclusive"/> is null until the owner chooses, and guests then see no tax statement.
/// </summary>
/// <param name="TaxInclusive">Prices include tax (true), don't include it (false), or not chosen yet (null).</param>
/// <param name="Note">The owner's price note by language; empty if there is none.</param>
public sealed record LocationPriceDisplay(
    [property: JsonPropertyName("taxInclusive")] bool? TaxInclusive,
    [property: JsonPropertyName("note")] IReadOnlyDictionary<string, string> Note)
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Nothing chosen, no note: the column's default <c>{}</c>.</summary>
    public static LocationPriceDisplay None { get; } = new(null, new Dictionary<string, string>(StringComparer.Ordinal));

    public static LocationPriceDisplay Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return None;
        }

        var parsed = JsonSerializer.Deserialize<LocationPriceDisplay>(json, Json) ?? None;
        return parsed.Note is null ? parsed with { Note = None.Note } : parsed;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}
