using System.Text;
using System.Text.Json;
using MenuX.Catalog.Contracts;
using MenuX.Media.Contracts;
using MenuX.Menus.Contracts;
using MenuX.Menus.Domain;
using MenuX.Publishing.Domain;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Snapshot schema v1 (doc 06 §6.1; D5-18): deterministic content-only serialization, SHA-256, validation
/// codes and the 500 KB limit. Determinism is what makes content addressing and UNCHANGED (D5-10) work.
/// </summary>
public sealed class SnapshotBuilderTests
{
    private static readonly Guid Menu = Guid.Parse("01930000-0000-7000-8000-000000000001");
    private static readonly Guid Mains = Guid.Parse("01930000-0000-7000-8000-0000000000a1");
    private static readonly Guid Sides = Guid.Parse("01930000-0000-7000-8000-0000000000a2");
    private static readonly Guid Hidden = Guid.Parse("01930000-0000-7000-8000-0000000000a3");
    private static readonly Guid Burger = Guid.Parse("01930000-0000-7000-8000-0000000000b1");
    private static readonly Guid Fries = Guid.Parse("01930000-0000-7000-8000-0000000000b2");
    private static readonly Guid Shake = Guid.Parse("01930000-0000-7000-8000-0000000000b3");
    private static readonly Guid Soda = Guid.Parse("01930000-0000-7000-8000-0000000000b4");
    private static readonly Guid Image = Guid.Parse("01930000-0000-7000-8000-0000000000c1");
    private static readonly Guid Sauces = Guid.Parse("01930000-0000-7000-8000-0000000000d1");
    private static readonly Guid OldSauces = Guid.Parse("01930000-0000-7000-8000-0000000000d2");

    [Fact]
    public void The_same_content_in_any_input_order_gives_the_same_bytes_and_hash()
    {
        var a = SnapshotBuilder.Build(Source(), Items(), Images());
        var b = SnapshotBuilder.Build(
            Source() with
            {
                Name = Text(("ar-AE", "غداء"), ("en-US", "Lunch")), // other insertion order
                Sections = [.. Source().Sections.Reverse()],
                Placements = [.. Source().Placements.Reverse()],
            },
            [.. Items().Reverse().Select(i => i with { Allergens = [.. i.Allergens.Reverse()] })],
            Images());
        Assert.True(a.IsValid, string.Join(", ", a.Errors.Select(e => e.Code)));
        Assert.Equal(a.Content, b.Content);
        Assert.Equal(a.Hash, b.Hash);
        Assert.Matches("^[0-9a-f]{64}$", a.Hash!);
    }

    [Fact]
    public void Locations_schedule_versions_and_changeSeq_are_not_part_of_the_content()
    {
        var a = SnapshotBuilder.Build(Source(), Items(), Images());
        var b = SnapshotBuilder.Build(
            Source() with
            {
                DraftVersion = 99,
                SourceChangeSeq = 42,
                LocationIds = [Guid.CreateVersion7(), Guid.CreateVersion7()],
                Schedule = new MenuPublishSchedule([new(DayOfWeek.Monday, new(11, 0), new(15, 0))], []),
            },
            Items(), Images());
        Assert.Equal(a.Hash, b.Hash); // compared separately against CURRENT (D5-10)
    }

    [Fact]
    public void Any_content_change_changes_the_hash()
    {
        var baseline = SnapshotBuilder.Build(Source(), Items(), Images()).Hash;
        var changes = new (string Label, SnapshotResult Result)[]
        {
            ("menu name", SnapshotBuilder.Build(Source() with { Name = Text(("en-US", "Dinner")) }, Items(), Images())),
            ("sold out", SnapshotBuilder.Build(Source() with { Placements = [.. Source().Placements.Select(p => p with { SoldOut = p.ItemId == Fries })] }, Items(), Images())),
            ("override", SnapshotBuilder.Build(Source() with { Placements = [.. Source().Placements.Select(p => p.ItemId == Soda ? p with { PriceOverride = new(300, "USD") } : p)] }, Items(), Images())),
            ("section order", SnapshotBuilder.Build(Source() with { Sections = [.. Source().Sections.Select(x => x.Id == Mains ? x with { Rank = "z" } : x)] }, Items(), Images())),
            ("item order", SnapshotBuilder.Build(Source() with { Placements = [.. Source().Placements, new MenuPublishPlacement(Mains, Fries, "0", null, false, false)] }, Items(), Images())),
            ("catalog price", SnapshotBuilder.Build(Source(), [.. Items().Select(i => i.Id == Burger ? i with { Price = new(1300, "USD") } : i)], Images())),
            ("allergen", SnapshotBuilder.Build(Source(), [.. Items().Select(i => i.Id == Burger ? i with { Allergens = ["egg"] } : i)], Images())),
            ("rendition", SnapshotBuilder.Build(Source(), Items(), [new PublishImage(Image, [new(640, 480, $"t/x/processed/{Image}/640.webp")])])),
        };
        foreach (var (label, result) in changes)
        {
            Assert.True(result.IsValid, label);
            Assert.True(baseline != result.Hash, $"{label} must change the hash");
        }
    }

    [Fact]
    public void The_content_follows_schema_v1()
    {
        var result = SnapshotBuilder.Build(Source(), Items(), Images());
        var json = Encoding.UTF8.GetString(result.Content!);
        Assert.DoesNotContain('\n', json); // no insignificant whitespace
        Assert.DoesNotContain("\": ", json, StringComparison.Ordinal);
        Assert.DoesNotContain(", \"", json, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(result.Content);
        var root = doc.RootElement;
        Assert.Equal(["description", "menuId", "name", "schemaVersion", "sections"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(["ar-AE", "en-US"], root.GetProperty("name").EnumerateObject().Select(p => p.Name)); // every language

        // Visible sections in rank order; hidden sections and hidden placements are left out.
        var sections = root.GetProperty("sections").EnumerateArray().ToList();
        Assert.Equal([Mains, Sides], sections.Select(s => s.GetProperty("id").GetGuid()));
        Assert.Equal([Burger], sections[0].GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal([Fries, Soda], sections[1].GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));

        var burger = sections[0].GetProperty("items")[0];
        Assert.Equal(1250, burger.GetProperty("price").GetProperty("amount").GetInt64());
        Assert.Equal("USD", burger.GetProperty("price").GetProperty("currency").GetString()); // currency on every price
        Assert.False(burger.GetProperty("priceOverridden").GetBoolean());
        Assert.Equal(["egg", "milk"], burger.GetProperty("allergens").EnumerateArray().Select(a => a.GetString())); // codes, sorted
        Assert.Equal([Sauces], burger.GetProperty("modifierGroups").EnumerateArray().Select(g => g.GetProperty("id").GetGuid())); // archived group left out
        Assert.Equal(Image, burger.GetProperty("image").GetProperty("assetId").GetGuid());
        Assert.Equal([320, 640], burger.GetProperty("image").GetProperty("renditions").EnumerateArray().Select(r => r.GetProperty("width").GetInt32()));

        var fries = sections[1].GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, fries.GetProperty("price").ValueKind); // each size has its own price (D7-8)
        Assert.False(fries.GetProperty("priceOverridden").GetBoolean());
        Assert.Equal(JsonValueKind.Null, fries.GetProperty("image").ValueKind);
        Assert.Equal([300, 450], fries.GetProperty("variants").EnumerateArray().Select(v => v.GetProperty("price").GetProperty("amount").GetInt64()));

        var soda = sections[1].GetProperty("items")[1];
        Assert.Equal(250, soda.GetProperty("price").GetProperty("amount").GetInt64()); // the menu price wins
        Assert.True(soda.GetProperty("priceOverridden").GetBoolean());
        Assert.False(StoredSnapshot.HasPriceConflict(result.Content!));
    }

    [Fact]
    public void A_menu_price_on_a_visible_item_with_sizes_is_a_conflict_and_a_hidden_one_is_not()
    {
        MenuPublishSource Conflict(bool hidden, bool hiddenSection) => Source() with
        {
            Sections = [.. Source().Sections.Select(s => s.Id == Sides ? s with { Hidden = hiddenSection } : s)],
            Placements = [.. Source().Placements.Select(p => p.ItemId == Fries ? p with { PriceOverride = new(400, "USD"), Hidden = hidden } : p)],
        };

        var error = Assert.Single(SnapshotBuilder.Build(Conflict(false, false), Items(), Images()).Errors);
        Assert.Equal((PublishErrorCodes.PriceConflict, (Guid?)Fries), (error.Code, error.ItemId));
        Assert.True(SnapshotBuilder.Build(Conflict(true, false), Items(), Images()).IsValid); // guests don't see it
        Assert.True(SnapshotBuilder.Build(Conflict(false, true), Items(), Images()).IsValid);

        // Resolved on purpose, either way.
        Assert.True(SnapshotBuilder.Build(Source(), Items(), Images()).IsValid);
        Assert.True(SnapshotBuilder.Build(Conflict(false, false), [.. Items().Select(i => i.Id == Fries ? i with { Variants = [] } : i)], Images()).IsValid);
    }

    // ---- reading a stored snapshot for a rollback (D6-4) -------------------------------------------------

    [Fact]
    public void The_photos_of_a_stored_snapshot_are_read_once_per_item_with_the_item_name()
    {
        var source = Source() with { Placements = [.. Source().Placements, new MenuPublishPlacement(Sides, Burger, "z", null, false, false)] }; // twice on the menu
        var stored = SnapshotBuilder.Build(source, Items(), Images());
        Assert.True(StoredSnapshot.Matches(stored.Content!, stored.Hash!));
        Assert.False(StoredSnapshot.Matches([.. stored.Content!, (byte)' '], stored.Hash!));

        var photo = Assert.Single(StoredSnapshot.Photos(stored.Content!));
        Assert.Equal((Burger, Image), (photo.ItemId, photo.AssetId));
        Assert.Equal(Items()[0].Name["en-US"], photo.ItemName["en-US"]);
        Assert.Equal(2, photo.RenditionKeys.Count);
    }

    [Fact]
    public void A_photo_is_missing_when_the_asset_or_one_of_its_files_is_gone()
    {
        var photos = StoredSnapshot.Photos(SnapshotBuilder.Build(Source(), Items(), Images()).Content!);
        Assert.Empty(StoredSnapshot.MissingPhotos(photos, Images()));
        foreach (var ready in new PublishImage[][] { [], [Images()[0] with { Renditions = [Images()[0].Renditions[0]] }] })
        {
            var error = Assert.Single(StoredSnapshot.MissingPhotos(photos, ready));
            Assert.Equal((PublishErrorCodes.ImageUnavailable, (Guid?)Burger), (error.Code, error.ItemId));
            Assert.NotEmpty(error.ItemName!);
        }
    }

    [Fact]
    public void Validation_reports_every_problem_with_its_code_and_item()
    {
        var unknown = Guid.CreateVersion7();
        var source = Source() with
        {
            LocationIds = [.. Enumerable.Range(0, 91).Select(_ => Guid.CreateVersion7())],
            Placements = [.. Source().Placements, new MenuPublishPlacement(Sides, unknown, "b", null, false, false)],
        };
        var items = Items().Select(i => i.Id switch
        {
            _ when i.Id == Burger => i with { Status = "archived" },
            _ when i.Id == Fries => i with { Price = null, Variants = [], ImageAssetId = Guid.CreateVersion7() },
            _ => i,
        }).ToList();
        var source2 = source with { Placements = [.. source.Placements.Select(p => p.ItemId == Fries ? p with { PriceOverride = null } : p)] };

        var result = SnapshotBuilder.Build(source2, items, Images());
        Assert.False(result.IsValid);
        Assert.Null(result.Content);
        Assert.Equal(
            [
                (PublishErrorCodes.TooManyLocations, (Guid?)null),
                (PublishErrorCodes.ItemArchived, Burger),
                (PublishErrorCodes.PriceMissing, Fries),
                (PublishErrorCodes.ImageUnavailable, Fries),
                (PublishErrorCodes.ItemMissing, unknown),
            ],
            result.Errors.Select(e => (e.Code, e.ItemId)));

        // Hidden placements aren't published, so they aren't validated either.
        Assert.True(SnapshotBuilder.Build(Source(), [.. Items().Select(i => i.Id == Shake ? i with { Status = "archived" } : i)], Images()).IsValid);
    }

    [Fact]
    public void A_snapshot_over_500_KB_fails_and_is_never_truncated()
    {
        var big = new string('x', SnapshotBuilder.MaxBytes);
        var result = SnapshotBuilder.Build(Source() with { Description = Text(("en-US", big)) }, Items(), Images());
        Assert.False(result.IsValid);
        Assert.Null(result.Content);
        Assert.Equal(PublishErrorCodes.SnapshotTooLarge, Assert.Single(result.Errors).Code);

        var current = SnapshotBuilder.Build(Source(), Items(), Images()).Content!.Length;
        var padding = SnapshotBuilder.MaxBytes - current + "Served daily".Length; // replaces the existing description
        var fits = SnapshotBuilder.Build(Source() with { Description = Text(("en-US", new string('x', padding))) }, Items(), Images());
        Assert.True(fits.IsValid);
        Assert.Equal(SnapshotBuilder.MaxBytes, fits.Content!.Length); // exactly at the limit is allowed
    }

    [Fact]
    public void A_design_is_part_of_the_content_and_a_menu_without_one_keeps_the_bytes_it_always_had()
    {
        // The hash of this example on main before designs existed (2026-12-27): old versions and UNCHANGED depend on it.
        var plain = SnapshotBuilder.Build(Source(), Items(), Images());
        Assert.Equal(HashBeforeDesigns, plain.Hash);

        var burgundy = SnapshotBuilder.Build(Source() with { Design = ExampleDesign("burgundy") }, Items(), Images());
        var olive = SnapshotBuilder.Build(Source() with { Design = ExampleDesign("olive") }, Items(), Images());
        Assert.Equal(3, new[] { plain.Hash, burgundy.Hash, olive.Hash }.Distinct().Count());
        Assert.Equal(burgundy.Hash, SnapshotBuilder.Build(Source() with { Design = ExampleDesign("burgundy") }, Items(), Images()).Hash);

        // Everything that reads a stored version works as before.
        Assert.Equal(StoredSnapshot.Photos(plain.Content!).Select(p => p.AssetId), StoredSnapshot.Photos(burgundy.Content!).Select(p => p.AssetId));
        Assert.Equal(StoredSnapshot.Name(plain.Content!), StoredSnapshot.Name(burgundy.Content!));
    }

    [Fact]
    public void The_fonts_are_part_of_the_content_and_a_design_without_them_keeps_the_bytes_it_always_had()
    {
        // The hash of this example on main before font combinations existed (2026-12-27).
        var plain = SnapshotBuilder.Build(Source() with { Design = ExampleDesign("burgundy") }, Items(), Images());
        Assert.Equal(HashBeforeTypographies, plain.Hash);

        var elegant = SnapshotBuilder.Build(Source() with { Design = ExampleDesign("burgundy", typography: "elegant-heritage") }, Items(), Images());
        Assert.NotEqual(plain.Hash, elegant.Hash);
        using var json = JsonDocument.Parse(elegant.Content!);
        Assert.Equal("""{"key":"elegant-heritage","own":false,"version":1}""", json.RootElement.GetProperty("design").GetProperty("typography").GetRawText());
    }

    [Fact]
    public void The_preview_is_the_published_content_and_shows_problems_beside_it()
    {
        var (content, problems) = SnapshotBuilder.Preview(Source(), Items(), Images());
        Assert.Equal(SnapshotBuilder.Build(Source(), Items(), Images()).Content, content);
        Assert.Empty(problems);

        (content, problems) = SnapshotBuilder.Preview(Source(), [.. Items().Where(i => i.Id != Soda)], []);
        Assert.Equal([PublishErrorCodes.ItemMissing, PublishErrorCodes.ImageUnavailable], problems.Select(p => p.Code).Order(StringComparer.Ordinal).Reverse());
        using var json = JsonDocument.Parse(content);
        Assert.Equal(2, json.RootElement.GetProperty("sections").GetArrayLength());
    }

    // ---- fixtures ----------------------------------------------------------------------------------

    private const string HashBeforeTypographies = "e049df96348891c39ddd2a8a323790cfc4b96b2e56628a1fc3cfb767a760b21f";

    private const string HashBeforeDesigns = "38665cc4d183388adbca20ce4bb603e4d69c5e3f5f6964f633b899418a0791ac";

    internal static MenuPublishSource ExampleSource() => Source();

    internal static MenuPublishDesign ExampleDesign(string palette, string template = "classic-heritage", string? typography = null)
    {
        var design = MenuDesigns.Choose(template, new Dictionary<string, string> { ["palette"] = palette }, typography, null, (_, _) => { })!;
        var version = MenuDesigns.Of(design);
        var fonts = design.Typography is { } t ? MenuTypographies.Of(t) : null;
        return new MenuPublishDesign(
            version.Key, version.Version, version.Kind, design.Options, version.ColorsOf(design),
            fonts is null ? null : new MenuPublishTypography(fonts.Key, fonts.Version, fonts.IsOwn));
    }

    internal static PublishCatalogItem[] ExampleItems() => Items();

    internal static PublishImage[] ExampleImages() => Images();

    private static Dictionary<string, string> Text(params (string Language, string Value)[] values) =>
        values.ToDictionary(v => v.Language, v => v.Value, StringComparer.Ordinal);

    private static MenuPublishSource Source() => new(
        Menu, DraftVersion: 7, SourceChangeSeq: 6, Status: "draft",
        Name: Text(("en-US", "Lunch"), ("ar-AE", "غداء")),
        Description: Text(("en-US", "Served daily")),
        LocationIds: [Guid.Parse("01930000-0000-7000-8000-0000000000e1")],
        Schedule: null,
        Sections:
        [
            new(Mains, Text(("en-US", "Mains")), Text(), false, "a"),
            new(Sides, Text(("en-US", "Sides")), Text(), false, "b"),
            new(Hidden, Text(("en-US", "Secret")), Text(), true, "c"),
        ],
        Placements:
        [
            new(Mains, Burger, "a", null, false, false),
            new(Mains, Shake, "b", null, true, false), // hidden placement
            new(Sides, Fries, "a", null, false, false),
            new(Sides, Soda, "aa", new MenuPublishPrice(250, "USD"), false, false),
            new(Hidden, Shake, "a", null, false, false), // in a hidden section
        ]);

    private static PublishCatalogItem[] Items() =>
    [
        new(Burger, "active", Text(("en-US", "Cheese burger")), Text(), new PublishPrice(1250, "USD"), [],
            [
                new PublishModifierGroup(Sauces, Text(("en-US", "Sauce")), 0, 1, "active", [new(Guid.Parse("01930000-0000-7000-8000-0000000000f1"), Text(("en-US", "Ketchup")), new PublishPrice(0, "USD"))]),
                new PublishModifierGroup(OldSauces, Text(("en-US", "Old")), 0, 1, "archived", []),
            ],
            ["milk", "egg"], ["vegetarian"], false, false, null, 650, Image),
        new(Fries, "active", Text(("en-US", "Fries")), Text(), null,
            [
                new PublishVariant(Guid.Parse("01930000-0000-7000-8000-0000000000f2"), Text(("en-US", "Small")), new PublishPrice(300, "USD"), null),
                new PublishVariant(Guid.Parse("01930000-0000-7000-8000-0000000000f3"), Text(("en-US", "Large")), new PublishPrice(450, "USD"), null),
            ],
            [], [], [], null, null, null, null, null),
        new(Soda, "active", Text(("en-US", "Soda"), ("ar-AE", "صودا")), Text(), new PublishPrice(200, "USD"), [], [], [], [], null, null, null, null, null),
        new(Shake, "active", Text(("en-US", "Shake")), Text(), new PublishPrice(500, "USD"), [], [], ["milk"], [], null, null, null, null, null),
    ];

    private static PublishImage[] Images() =>
    [
        new(Image, [new(640, 480, $"t/x/processed/{Image}/640.webp"), new(320, 240, $"t/x/processed/{Image}/320.webp")]),
    ];
}
