using System.Security.Cryptography;
using System.Text.Json;
using MenuX.Media.Contracts;

namespace MenuX.Publishing.Domain;

/// <summary>A photo used by a published item of a stored snapshot.</summary>
public sealed record SnapshotPhoto(Guid ItemId, IReadOnlyDictionary<string, string> ItemName, Guid AssetId, IReadOnlyList<string> RenditionKeys);

/// <summary>Reads a stored snapshot (schema v1, doc 06 §6.1) for a rollback, the menu name and the photo copies. Pure.</summary>
public static class StoredSnapshot
{
    /// <summary>True if the content is what was published: its SHA-256 is the version's checksum.</summary>
    public static bool Matches(byte[] content, string checksum) =>
        string.Equals(Convert.ToHexStringLower(SHA256.HashData(content)), checksum, StringComparison.Ordinal);

    public static IReadOnlyList<SnapshotPhoto> Photos(byte[] content)
    {
        using var snapshot = JsonDocument.Parse(content);
        var photos = new Dictionary<(Guid, Guid), SnapshotPhoto>();
        foreach (var item in snapshot.RootElement.GetProperty("sections").EnumerateArray().SelectMany(s => s.GetProperty("items").EnumerateArray()))
        {
            if (item.GetProperty("image") is not { ValueKind: JsonValueKind.Object } image)
            {
                continue;
            }

            var photo = new SnapshotPhoto(
                item.GetProperty("id").GetGuid(),
                item.GetProperty("name").EnumerateObject().ToDictionary(n => n.Name, n => n.Value.GetString() ?? string.Empty, StringComparer.Ordinal),
                image.GetProperty("assetId").GetGuid(),
                [.. image.GetProperty("renditions").EnumerateArray().Select(r => r.GetProperty("key").GetString()!)]);
            photos.TryAdd((photo.ItemId, photo.AssetId), photo); // an item can be in several sections
        }

        return [.. photos.Values];
    }

    /// <summary>The published menu name by language (D7-14).</summary>
    public static IReadOnlyDictionary<string, string> Name(byte[] content)
    {
        using var snapshot = JsonDocument.Parse(content);
        return snapshot.RootElement.GetProperty("name").EnumerateObject()
            .ToDictionary(n => n.Name, n => n.Value.GetString() ?? string.Empty, StringComparer.Ordinal);
    }

    /// <summary>
    /// D7-8: the version has an item with sizes and a menu price. Only versions published before the rule can; guests
    /// see the size prices.
    /// </summary>
    public static bool HasPriceConflict(byte[] content)
    {
        using var snapshot = JsonDocument.Parse(content);
        return snapshot.RootElement.GetProperty("sections").EnumerateArray().SelectMany(s => s.GetProperty("items").EnumerateArray())
            .Any(i => i.GetProperty("priceOverridden").GetBoolean() && i.GetProperty("variants").GetArrayLength() > 0);
    }

    /// <summary>One error per item whose photo, or a file of it, no longer exists: guests must not see broken images (D6-4).</summary>
    public static IReadOnlyList<PublishError> MissingPhotos(IReadOnlyList<SnapshotPhoto> photos, IReadOnlyList<PublishImage> readyImages)
    {
        ArgumentNullException.ThrowIfNull(photos);
        ArgumentNullException.ThrowIfNull(readyImages);
        var files = readyImages.ToDictionary(i => i.AssetId, i => i.Renditions.Select(r => r.Key).ToHashSet(StringComparer.Ordinal));
        return [.. photos
            .Where(p => !files.TryGetValue(p.AssetId, out var keys) || !p.RenditionKeys.All(keys.Contains))
            .Select(p => new PublishError(PublishErrorCodes.ImageUnavailable,
                "This version uses a photo that was deleted, so it can't be restored.", p.ItemId, ItemName: p.ItemName))];
    }
}
