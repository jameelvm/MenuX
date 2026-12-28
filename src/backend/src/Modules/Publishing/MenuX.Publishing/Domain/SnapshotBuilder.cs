using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MenuX.Catalog.Contracts;
using MenuX.Media.Contracts;
using MenuX.Menus.Contracts;

namespace MenuX.Publishing.Domain;

/// <summary>Error codes of a publish job (doc 04 §4.1; D5-18).</summary>
public static class PublishErrorCodes
{
    public const string ItemMissing = "item_missing";
    public const string ItemArchived = "item_archived";
    public const string PriceMissing = "price_missing";

    /// <summary>D7-8: a menu price on a visible item with sizes; the owner removes the menu price or the sizes.</summary>
    public const string PriceConflict = "price_conflict";

    public const string ImageUnavailable = "image_unavailable";
    public const string TooManyLocations = "too_many_locations";
    public const string SnapshotTooLarge = "snapshot_too_large";
    public const string TenantNotActive = "tenant_not_active";
    public const string TenantStatusUnverified = "tenant_status_unverified";
    public const string AttemptsExhausted = "attempts_exhausted";

    /// <summary>[D] ROLLBACK: the stored content of the version to restore is gone (cleaned up) or damaged.</summary>
    public const string VersionUnavailable = "version_unavailable";

    /// <summary>
    /// [D] PUBLISH: <c>CURRENT</c> moved during the job, twice (doc 04 §4.1: retry the commit once, then FAILED).
    /// ROLLBACK and UNPUBLISH: <c>CURRENT</c> isn't at the revision the member saw (D6-1).
    /// </summary>
    public const string PublicationChanged = "publication_changed";

    /// <summary>
    /// [D] The menu was committed, but the tenant is being deleted before its manifests were rebuilt: nothing is written
    /// for such a tenant, so the job ends instead of waiting for LIVE (D5-19).
    /// </summary>
    public const string TenantDeleted = "tenant_deleted";
}

/// <param name="ItemName">The item's name by language, for items of an old version that may not be in the draft or catalog any more.</param>
public sealed record PublishError(
    string Code, string Message, Guid? ItemId = null, Guid? LocationId = null, IReadOnlyDictionary<string, string>? ItemName = null);

/// <summary>A built snapshot: canonical bytes, their SHA-256 (lowercase hex) and the number of published items, or the validation errors.</summary>
public sealed record SnapshotResult(IReadOnlyList<PublishError> Errors, byte[]? Content, string? Hash, int ItemCount = 0)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Snapshot schema v1 (doc 06 §6.1; D5-18): the menu's content only — no publish number, time, job ID,
/// locations or schedule — serialized deterministically (ordinal key order, arrays in display order, no
/// insignificant whitespace, UTF-8), so the same draft and catalog state always give the same bytes and hash.
/// Pure: all inputs are passed in.
/// </summary>
public static class SnapshotBuilder
{
    public const int SchemaVersion = 1;

    /// <summary>F4: at most 90 locations per menu.</summary>
    public const int MaxLocations = 90;

    /// <summary>D5-18: 500 KB of serialized content; larger fails, never truncated.</summary>
    public const int MaxBytes = 500 * 1024;

    public static SnapshotResult Build(
        MenuPublishSource source, IReadOnlyCollection<PublishCatalogItem> catalogItems, IReadOnlyCollection<PublishImage> readyImages)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(catalogItems);
        ArgumentNullException.ThrowIfNull(readyImages);
        var (snapshot, errors, itemCount) = Compose(source, catalogItems, readyImages);
        if (errors.Count > 0)
        {
            return new SnapshotResult(errors, null, null);
        }

        var content = Canonical(snapshot);
        return TooLarge(content) is { } tooLarge
            ? new SnapshotResult([tooLarge], null, null)
            : new SnapshotResult([], content, Convert.ToHexStringLower(SHA256.HashData(content)), itemCount);
    }

    /// <summary>
    /// The same content for the preview (MB-8), also when something would block a publish: those problems are returned
    /// beside it, and items that can't be shown are left out.
    /// </summary>
    public static (byte[] Content, IReadOnlyList<PublishError> Problems) Preview(
        MenuPublishSource source, IReadOnlyCollection<PublishCatalogItem> catalogItems, IReadOnlyCollection<PublishImage> readyImages)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(catalogItems);
        ArgumentNullException.ThrowIfNull(readyImages);
        var (snapshot, errors, _) = Compose(source, catalogItems, readyImages);
        var content = Canonical(snapshot);
        return (content, TooLarge(content) is { } tooLarge ? [.. errors, tooLarge] : errors);
    }

    private static PublishError? TooLarge(byte[] content) => content.Length <= MaxBytes
        ? null
        : new(PublishErrorCodes.SnapshotTooLarge,
            $"The menu is too large to publish ({content.Length / 1024} KB; the limit is {MaxBytes / 1024} KB). Split it into smaller menus.");

    private static (JsonObject Snapshot, List<PublishError> Errors, int ItemCount) Compose(
        MenuPublishSource source, IReadOnlyCollection<PublishCatalogItem> catalogItems, IReadOnlyCollection<PublishImage> readyImages)
    {
        var errors = new List<PublishError>();
        if (source.LocationIds.Count > MaxLocations)
        {
            errors.Add(new(PublishErrorCodes.TooManyLocations, $"A menu can be offered at {MaxLocations} locations at most; this one has {source.LocationIds.Count}."));
        }

        var items = catalogItems.ToDictionary(i => i.Id);
        var images = readyImages.ToDictionary(i => i.AssetId);
        var sections = new JsonArray();
        var itemCount = 0;
        foreach (var section in source.Sections.Where(s => !s.Hidden).OrderBy(s => s.Rank, StringComparer.Ordinal))
        {
            var placed = new JsonArray();
            foreach (var placement in source.Placements
                .Where(p => p.SectionId == section.Id && !p.Hidden)
                .OrderBy(p => p.Rank, StringComparer.Ordinal))
            {
                if (!items.TryGetValue(placement.ItemId, out var item))
                {
                    errors.Add(new(PublishErrorCodes.ItemMissing, "An item on this menu no longer exists in the catalog. Remove it from the menu.", placement.ItemId));
                    continue;
                }

                if (item.Status != "active")
                {
                    errors.Add(new(PublishErrorCodes.ItemArchived, "An item on this menu is archived in the catalog. Restore it or remove it from the menu.", item.Id));
                }

                var price = placement.PriceOverride is { } o ? new PublishPrice(o.Amount, o.Currency) : item.Price;
                if (price is null && item.Variants.Count == 0)
                {
                    errors.Add(new(PublishErrorCodes.PriceMissing, "An item on this menu has no price. Add a price in the catalog or a menu price.", item.Id));
                }

                if (placement.PriceOverride is not null && item.Variants.Count > 0)
                {
                    errors.Add(new(PublishErrorCodes.PriceConflict,
                        "An item on this menu has sizes and also a menu price. Remove the menu price, or remove the sizes in the catalog.", item.Id));
                }

                PublishImage? image = null;
                if (item.ImageAssetId is Guid assetId && !images.TryGetValue(assetId, out image))
                {
                    errors.Add(new(PublishErrorCodes.ImageUnavailable,
                        "An item's image was deleted, rejected or isn't ready. Replace or remove the image.", item.Id));
                }

                placed.Add(Item(item, price, placement.PriceOverride is not null, placement.SoldOut, image));
                itemCount++;
            }

            sections.Add(new JsonObject
            {
                ["id"] = section.Id,
                ["name"] = Text(section.Name),
                ["description"] = Text(section.Description),
                ["items"] = placed,
            });
        }

        var snapshot = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["menuId"] = source.MenuId,
            ["name"] = Text(source.Name),
            ["description"] = Text(source.Description),
            ["sections"] = sections,
        };
        if (source.Design is { } design)
        {
            // Optional (MB-6): a menu without a design keeps exactly the bytes and hash it had before designs existed.
            var look = new JsonObject
            {
                ["template"] = design.Template,
                ["version"] = design.Version,
                ["kind"] = design.Kind,
                ["options"] = Text(design.Options),
                ["colors"] = Text(design.Colors),
            };
            if (design.Typography is { } fonts)
            {
                // Optional too: a menu without a combination keeps its bytes, and guests see the design's own fonts.
                look["typography"] = new JsonObject { ["key"] = fonts.Key, ["version"] = fonts.Version, ["own"] = fonts.IsOwn };
            }

            snapshot["design"] = look;
        }

        return (snapshot, errors, itemCount);
    }

    /// <summary>
    /// The schedule as canonical JSON (null = no schedule, always available; D4-6), stored on <c>CURRENT</c> and
    /// <c>VER#</c> and compared as a string for UNCHANGED (D5-10). Windows sorted by day and start, overrides by date.
    /// </summary>
    public static string? ScheduleJson(MenuPublishSchedule? schedule)
    {
        if (schedule is null)
        {
            return null;
        }

        static string Time(TimeOnly t) => t.ToString("HH\\:mm", System.Globalization.CultureInfo.InvariantCulture);
        static JsonObject Window(TimeOnly start, TimeOnly end) => new() { ["start"] = Time(start), ["end"] = Time(end) };
        var json = new JsonObject
        {
            ["weekly"] = new JsonArray([.. schedule.Weekly
                .OrderBy(w => w.Day).ThenBy(w => w.Start).ThenBy(w => w.End)
                .Select(w => (JsonNode)new JsonObject { ["day"] = (int)w.Day, ["start"] = Time(w.Start), ["end"] = Time(w.End) })]),
            ["dateOverrides"] = new JsonArray([.. schedule.DateOverrides
                .OrderBy(o => o.From).ThenBy(o => o.To)
                .Select(o => (JsonNode)new JsonObject
                {
                    ["from"] = o.From.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    ["to"] = o.To.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    ["closed"] = o.Closed,
                    ["windows"] = new JsonArray([.. o.Windows.OrderBy(w => w.Start).Select(w => (JsonNode)Window(w.Start, w.End))]),
                })]),
        };
        return System.Text.Encoding.UTF8.GetString(Canonical(json));
    }

    /// <summary>Deterministic UTF-8 JSON: object keys in ordinal order, arrays as given, no whitespace.</summary>
    public static byte[] Canonical(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false, SkipValidation = false }))
        {
            Write(writer, node);
        }

        return stream.ToArray();
    }

    private static void Write(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var (key, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(key);
                    Write(writer, value);
                }

                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var value in array)
                {
                    Write(writer, value);
                }

                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

    private static JsonObject Item(PublishCatalogItem item, PublishPrice? price, bool overridden, bool soldOut, PublishImage? image) => new()
    {
        ["id"] = item.Id,
        ["name"] = Text(item.Name),
        ["description"] = Text(item.Description),
        ["price"] = Price(price),
        ["priceOverridden"] = overridden,
        ["variants"] = new JsonArray([.. item.Variants.Select(v => (JsonNode)new JsonObject
        {
            ["id"] = v.Id,
            ["name"] = Text(v.Name),
            ["price"] = Price(v.Price),
            ["calories"] = v.Calories,
        })]),

        // [A] Archived modifier groups are left out: a retired group isn't offered to guests (doc 06 §6.1).
        ["modifierGroups"] = new JsonArray([.. item.ModifierGroups.Where(g => g.Status == "active").Select(g => (JsonNode)new JsonObject
        {
            ["id"] = g.Id,
            ["name"] = Text(g.Name),
            ["minSelections"] = g.MinSelections,
            ["maxSelections"] = g.MaxSelections,
            ["options"] = new JsonArray([.. g.Options.Select(o => (JsonNode)new JsonObject
            {
                ["id"] = o.Id,
                ["name"] = Text(o.Name),
                ["priceDelta"] = Price(o.PriceDelta),
            })]),
        })]),
        ["allergens"] = Codes(item.Allergens),
        ["dietary"] = Codes(item.Dietary),
        ["containsPork"] = item.ContainsPork,
        ["containsAlcohol"] = item.ContainsAlcohol,
        ["halalStatus"] = item.HalalStatus,
        ["calories"] = item.Calories,
        ["soldOut"] = soldOut,
        ["image"] = image is null ? null : new JsonObject
        {
            ["assetId"] = image.AssetId,
            ["renditions"] = new JsonArray([.. image.Renditions.OrderBy(r => r.Width).Select(r => (JsonNode)new JsonObject
            {
                ["width"] = r.Width,
                ["height"] = r.Height,
                ["key"] = r.Key,
            })]),
        },
    };

    private static JsonObject? Price(PublishPrice? price) =>
        price is null ? null : new JsonObject { ["amount"] = price.Amount, ["currency"] = price.Currency };

    private static JsonObject Text(IReadOnlyDictionary<string, string> text)
    {
        var result = new JsonObject();
        foreach (var (language, value) in text.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            result[language] = value;
        }

        return result;
    }

    private static JsonArray Codes(IEnumerable<string> codes) =>
        new([.. codes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(c => (JsonNode)JsonValue.Create(c))]);
}
