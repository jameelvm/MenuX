using System.Text.Json;
using System.Text.Json.Nodes;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// The example guest files in <c>tests/guest-files</c> (slice 7a, D7-15) are exactly what the production code writes, so
/// the guest app (7c) and the backend are tested against the same format. A format change shows up here as a diff.
/// Regenerate with <c>MENUX_UPDATE_GUEST_FILES=1 dotnet test ...</c>.
/// </summary>
public sealed class GuestFileExamplesTests
{
    private static readonly Guid Tenant = Guid.Parse("01930000-0000-7000-8000-00000000aaaa");
    private static readonly Guid Location = Guid.Parse("01930000-0000-7000-8000-00000000bbbb");
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string Folder = Path.Combine(RepoRoot(), "tests", "guest-files");

    public static TheoryData<string> Names => [.. Files().Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task The_example_is_what_the_backend_writes(string name)
    {
        var written = JsonNode.Parse(Files()[name])!;
        var path = Path.Combine(Folder, name);
        if (Environment.GetEnvironmentVariable("MENUX_UPDATE_GUEST_FILES") == "1")
        {
            Directory.CreateDirectory(Folder);
            await File.WriteAllTextAsync(path, written.ToJsonString(Indented).ReplaceLineEndings("\n") + "\n", TestContext.Current.CancellationToken);
        }

        Assert.True(File.Exists(path), $"{path} is missing. Run the tests with MENUX_UPDATE_GUEST_FILES=1.");
        var example = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.True(JsonNode.DeepEquals(example, written), $"tests/guest-files/{name} differs from what the backend writes.");
    }

    [Fact]
    public void Everything_new_in_the_manifest_is_optional_and_an_unavailable_location_shows_no_names()
    {
        var bare = State(LocationPriceDisplay.None);
        var json = JsonNode.Parse(ManifestDocument.Render(3, bare, [Pointer(name: null)]))!.AsObject();
        Assert.Equal(1, json["schemaVersion"]!.GetValue<int>());
        Assert.False(json.ContainsKey("taxInclusive")); // not chosen: no statement (D7-9)
        Assert.False(json.ContainsKey("priceNote"));
        Assert.False(json["menus"]![0]!.AsObject().ContainsKey("name"));

        // A note in a language the business no longer offers isn't shown.
        var foreign = State(new LocationPriceDisplay(false, new Dictionary<string, string> { ["es-US"] = "Sin impuestos" }));
        json = JsonNode.Parse(ManifestDocument.Render(3, foreign, []))!.AsObject();
        Assert.False(json["taxInclusive"]!.GetValue<bool>());
        Assert.False(json.ContainsKey("priceNote"));

        foreach (var hidden in new[] { Chosen() with { LocationStatus = "inactive" }, Chosen() with { Tenant = new(Tenant, TenantStatuses.Suspended, 2) } })
        {
            json = JsonNode.Parse(ManifestDocument.Render(3, hidden, [Pointer(Text())]))!.AsObject();
            Assert.Equal(["generation", "schemaVersion", "status"], json.Select(p => p.Key));
        }
    }

    [Fact]
    public void Every_public_input_changes_the_stored_inputs()
    {
        var baseline = Chosen();
        var changes = new[]
        {
            baseline with { BusinessName = "Other" }, baseline with { LocationName = "Other" }, baseline with { TimeZone = "America/Denver" },
            baseline with { PriceDisplay = baseline.PriceDisplay with { TaxInclusive = null } }, baseline with { PriceDisplay = baseline.PriceDisplay with { TaxInclusive = false } },
            baseline with { PriceDisplay = baseline.PriceDisplay with { Note = new Dictionary<string, string>() } },
            baseline with { BusinessName = "Palm\nCourt", LocationName = "Kitchen" }, baseline with { BusinessName = "Palm", LocationName = "Court\nKitchen" },
        };
        Assert.Equal(changes.Length + 1, changes.Append(baseline).Select(ManifestDocument.Inputs).Distinct().Count());
        Assert.Equal(ManifestDocument.Inputs(baseline), ManifestDocument.Inputs(Chosen()));
    }

    private static Dictionary<string, byte[]> Files()
    {
        var snapshot = SnapshotBuilder.Build(SnapshotBuilderTests.ExampleSource(), SnapshotBuilderTests.ExampleItems(), SnapshotBuilderTests.ExampleImages()).Content!;
        var code = new QrCode("EXAMPLEEXAMPLEEXAMPLEE", Location, "Table 1", QrCodes.Active, 1, 1, "palm-court", "downtown", DateTimeOffset.UnixEpoch, Guid.Empty, null, null);
        return new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["snapshot.json"] = snapshot,
            ["snapshot-design.json"] = Designed("burgundy", "classic-heritage"),
            ["snapshot-design-garden-fresh.json"] = Designed("garden", "garden-fresh"),
            ["snapshot-design-modern-minimal.json"] = Designed("sage", "modern-minimal"),
            ["snapshot-design-rustic-vintage.json"] = Designed("brick", "rustic-vintage"),
            ["snapshot-design-contemporary-arabic.json"] = Designed("teal", "contemporary-arabic"),
            ["snapshot-design-dark-elegance.json"] = Designed("gold", "dark-elegance"),
            ["snapshot-design-modern-bistro.json"] = Designed("green", "modern-bistro"),
            ["snapshot-design-rustic-bistro.json"] = Designed("wine", "rustic-bistro"),
            ["snapshot-design-typography.json"] = Designed("green", "modern-bistro", "cafe-sign"),
            ["snapshot-price-conflict.json"] = WithPriceConflict(snapshot),
            ["manifest.json"] = ManifestDocument.Render(7, Chosen(), [Pointer(StoredSnapshot.Name(snapshot))]),
            ["manifest-minimal.json"] = ManifestDocument.Render(1, State(LocationPriceDisplay.None), [Pointer(name: null)]),
            ["manifest-unavailable.json"] = ManifestDocument.Render(8, Chosen() with { LocationStatus = "inactive" }, []),
            ["qr.json"] = PublicRouteStorage.QrContent(Tenant, code),
        };
    }

    private static byte[] Designed(string palette, string template, string? typography = null) => SnapshotBuilder.Build(
        SnapshotBuilderTests.ExampleSource() with { Design = SnapshotBuilderTests.ExampleDesign(palette, template, typography) },
        SnapshotBuilderTests.ExampleItems(), SnapshotBuilderTests.ExampleImages()).Content!;

    /// <summary>What a version from before D7-8 can hold: a menu price on an item with sizes. Guests see the size prices.</summary>
    internal static byte[] WithPriceConflict(byte[] snapshot)
    {
        var json = JsonNode.Parse(snapshot)!;
        var item = json["sections"]!.AsArray().SelectMany(s => s!["items"]!.AsArray()).First(i => i!["variants"]!.AsArray().Count > 0)!;
        item["price"] = new JsonObject { ["amount"] = 999, ["currency"] = "USD" };
        item["priceOverridden"] = true;
        var content = SnapshotBuilder.Canonical(json);
        Assert.True(StoredSnapshot.HasPriceConflict(content));
        return content;
    }

    private static Dictionary<string, string> Text() => new() { ["en-US"] = "Lunch" };

    private static PublicLocationState State(LocationPriceDisplay display) => new(
        new TenantStatusSnapshot(Tenant, TenantStatuses.Active, 1), "us", "en-US", ["en-US", "ar-AE"], "active", "America/New_York",
        "Palm Court Kitchen", "Downtown", display);

    private static PublicLocationState Chosen() => State(new LocationPriceDisplay(true, new Dictionary<string, string>
    {
        ["en-US"] = "Prices are in US dollars.", ["ar-AE"] = "الأسعار بالدولار الأمريكي.",
    }));

    private static PublicationPointer Pointer(IReadOnlyDictionary<string, string>? name) => new(
        Guid.Parse("01930000-0000-7000-8000-000000000001"), PointerStatuses.Live, 4, 4, SnapshotStorage.Key(Tenant, new string('a', 64)), new string('a', 64), 7, 6, 7,
        [Location], """{"dateOverrides":[],"weekly":[{"day":1,"end":"15:00","start":"11:00"}]}""", DateTimeOffset.UnixEpoch, Guid.Empty, Guid.Empty, Name: name);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root (CLAUDE.md) not found.");
    }
}
