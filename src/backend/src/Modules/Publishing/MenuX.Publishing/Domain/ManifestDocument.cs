using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MenuX.Tenancy.Contracts;

namespace MenuX.Publishing.Domain;

/// <summary>
/// The public manifest of a location, format v1 (doc 06 §6.2; D5-19): which published menus guests may see there and
/// the settings that aren't in the snapshots (D5-18). A location that isn't available says only that, with no reason.
/// Menus are ordered by ID for stable output; the guest app sorts them by opening state and name (D7-7). The names,
/// <c>taxInclusive</c> and <c>priceNote</c> (slice 7a; D7-9, D7-14) are optional: absent when unknown or not chosen.
/// </summary>
public static class ManifestDocument
{
    public const int SchemaVersion = 1;
    public const string Available = "available";
    public const string Unavailable = "unavailable";

    public static byte[] Render(long generation, PublicLocationState state, IReadOnlyList<PublicationPointer> menus)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(menus);
        var json = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["generation"] = generation,
            ["status"] = state.IsAvailable ? Available : Unavailable,
        };
        if (state.IsAvailable)
        {
            json["timeZone"] = state.TimeZone;
            json["defaultLanguage"] = state.DefaultLanguage;
            json["languages"] = new JsonArray([.. state.SupportedLanguages.Select(l => (JsonNode)l)]);
            json["marketPack"] = state.MarketPack;
            json["businessName"] = state.BusinessName;
            json["locationName"] = state.LocationName;
            if (state.PriceDisplay.TaxInclusive is bool taxInclusive)
            {
                json["taxInclusive"] = taxInclusive;
            }

            // Only the languages the business still offers: a note in a removed language isn't shown.
            AddText(json, "priceNote", state.PriceDisplay.Note.Where(n => state.SupportedLanguages.Contains(n.Key, StringComparer.Ordinal)));
            json["menus"] = new JsonArray([.. menus.Select(m => (JsonNode)Menu(m))]);
        }

        return SnapshotBuilder.Canonical(json);
    }

    private static JsonObject Menu(PublicationPointer menu)
    {
        var json = new JsonObject
        {
            ["menuId"] = menu.MenuId.ToString("D"),
            ["publishNumber"] = menu.PublishNumber,
            ["snapshotKey"] = menu.SnapshotKey,
            ["schedule"] = menu.Schedule is null ? null : JsonNode.Parse(menu.Schedule),
        };
        if (menu.Name is not null)
        {
            AddText(json, "name", menu.Name);
        }

        return json;
    }

    private static void AddText(JsonObject json, string field, IEnumerable<KeyValuePair<string, string>> text)
    {
        var values = new JsonObject();
        foreach (var (language, value) in text)
        {
            values[language] = value;
        }

        if (values.Count > 0)
        {
            json[field] = values;
        }
    }

    /// <summary>
    /// What a manifest takes from Tenancy (D6-14), as a short hash stored with the build (<c>builtInputs</c>): the
    /// business's status and its version, market pack, languages and name, and the location's status, time zone, name,
    /// tax setting and price note. "v2" (slice 7a) also makes the reconciler rebuild every older manifest once. The
    /// reconciler compares it with PostgreSQL, so a change whose event was lost is still rebuilt.
    /// </summary>
    public static string Inputs(PublicLocationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        string[] parts =
        [
            "v2", state.Tenant.Status, state.Tenant.StatusVersion.ToString(CultureInfo.InvariantCulture), state.MarketPack,
            state.DefaultLanguage, string.Join(',', state.SupportedLanguages), state.LocationStatus ?? "-", state.TimeZone ?? "-",
            state.BusinessName, state.LocationName ?? "-", state.PriceDisplay.TaxInclusive?.ToString() ?? "-",
            JsonSerializer.Serialize(state.PriceDisplay.Note.OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => new[] { n.Key, n.Value })),
        ];
        var text = JsonSerializer.Serialize(parts); // unambiguous for any name
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}
