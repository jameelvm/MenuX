using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MenuX.Tenancy.Contracts;

namespace MenuX.Publishing.Domain;

/// <summary>
/// The public manifest of a location, format v1 (doc 06 §6.2; D5-19): which published menus guests may see there and
/// the settings that aren't in the snapshots (D5-18). A location that isn't available says only that, with no reason.
/// Menus are ordered by ID for stable output; the order guests see is not decided yet (week 7).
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
            json["menus"] = new JsonArray([.. menus.Select(m => (JsonNode)new JsonObject
            {
                ["menuId"] = m.MenuId.ToString("D"),
                ["publishNumber"] = m.PublishNumber,
                ["snapshotKey"] = m.SnapshotKey,
                ["schedule"] = m.Schedule is null ? null : JsonNode.Parse(m.Schedule),
            })]);
        }

        return SnapshotBuilder.Canonical(json);
    }

    /// <summary>
    /// What a manifest takes from Tenancy (D6-14), as a short hash stored with the build (<c>builtInputs</c>): the
    /// business's status and its version, market pack, languages, and the location's status and time zone. The
    /// reconciler compares it with PostgreSQL, so a change whose event was lost is still rebuilt.
    /// </summary>
    public static string Inputs(PublicLocationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        string[] parts =
        [
            "v1", state.Tenant.Status, state.Tenant.StatusVersion.ToString(CultureInfo.InvariantCulture), state.MarketPack,
            state.DefaultLanguage, string.Join(',', state.SupportedLanguages), state.LocationStatus ?? "-", state.TimeZone ?? "-",
        ];
        var text = string.Join('\n', parts); // an array, not params: the architecture rule can't read inline arrays
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}
