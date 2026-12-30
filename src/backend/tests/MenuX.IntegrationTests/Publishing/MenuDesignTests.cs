using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MenuX.Menus.Domain;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>The approved designs (doc 13 §1l): released versions never change (MB-7) and every palette is readable (WCAG 2.2 AA).</summary>
public sealed class MenuDesignTests
{
    /// <summary>
    /// The fingerprint of every released version. <b>Never edit or remove a line</b>: published menus and their old
    /// versions use it. A new look is a new version with a new line.
    /// </summary>
    private static readonly Dictionary<string, string> Released = new()
    {
        ["classic-heritage-1"] = "328e80a33327d58dabe180f4fd268b4a",
        ["contemporary-arabic-1"] = "23c8295f046ae9e42542bddfaa04d971",
        ["dark-elegance-1"] = "bc6982cb47d4eb802273c8bdc650a9c7",
        ["garden-fresh-1"] = "976104f7cb3c4c4243354c8845e78fa9",
        ["modern-bistro-1"] = "d3ea3ed4a22e1d09c1f2943d3115daee",
        ["modern-minimal-1"] = "856c7e25f124c97a65579e19abf44b9e",
        ["rustic-bistro-1"] = "fd5a65c61b6cb2b596bcf3c1c77379cf",
        ["rustic-vintage-1"] = "cd6240f32b7a4ff51d648700b4fbcf27",
    };

    [Fact]
    public void Released_versions_are_never_changed_or_removed()
    {
        var now = MenuDesigns.All.ToDictionary(t => $"{t.Key}-{t.Version}", Fingerprint);
        Assert.Equal(Released.OrderBy(r => r.Key, StringComparer.Ordinal), now.OrderBy(r => r.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void Every_palette_is_readable()
    {
        foreach (var (template, palette) in MenuDesigns.All.SelectMany(t => t.Palettes.Select(p => (t, p))))
        {
            var c = palette.Colors;
            foreach (var behind in new[] { "background", "surface", "note" })
            {
                foreach (var text in new[] { "text", "muted", "heading", "extra" })
                {
                    Check(c[text], c[behind], $"{text} on {behind}");
                }
            }

            Check("#ffffff", c["brand"], "white on brand");
            if (c.TryGetValue("onDark", out var onDark))
            {
                Check(onDark, c["header"], "onDark on header");
                Check(onDark, c["panel"], "onDark on panel");
            }

            void Check(string text, string behind, string what) =>
                Assert.True(Contrast(text, behind) >= 4.5, $"{template.Key} {palette.Key}: {what} is {Contrast(text, behind):0.0}, at least 4.5 is needed.");
        }
    }

    [Fact]
    public void Released_font_combinations_are_never_changed_or_removed()
    {
        // Never edit or remove a line: published menus and their old versions use it. Add new versions only.
        string[] released =
        [
            "modern-bistro: cafe-sign-1", "modern-bistro: soft-bistro-1 own",
            "garden-fresh: garden-classic-1 own", "garden-fresh: fresh-market-1",
            "rustic-bistro: trattoria-1", "rustic-bistro: country-table-1 own",
            "classic-heritage: elegant-heritage-1", "classic-heritage: heritage-1 own",
            "modern-minimal: pure-1 own", "modern-minimal: gallery-1",
            "rustic-vintage: old-paper-1 own", "rustic-vintage: printing-press-1",
            "contemporary-arabic: calligrapher-1", "contemporary-arabic: palace-1 own",
            "dark-elegance: luxury-editorial-1", "dark-elegance: golden-age-1 own",
        ];
        Assert.Equal(released, MenuTypographies.All.Select(c => $"{c.Template}: {c.Key}-{c.Version}{(c.IsOwn ? " own" : "")}"));
        Assert.All(MenuDesigns.All, t => Assert.Single(MenuTypographies.For(t.Key), c => c.IsOwn));
    }

    [Fact]
    public void Only_the_fonts_of_the_chosen_design_are_accepted()
    {
        foreach (var wrong in new[] { "trattoria", "Cafe-Sign", "", "https://fonts.example.test/a.css" })
        {
            var errors = new List<string>();
            Assert.Null(MenuDesigns.Choose("modern-bistro", null, wrong, null, (field, _) => errors.Add(field)));
            Assert.Equal(["design.typography"], errors);
        }

        Assert.Equal(new MenuTypography("cafe-sign", 1), MenuDesigns.Choose("modern-bistro", null, "cafe-sign", null, (_, _) => { })!.Typography);
        Assert.Null(MenuDesigns.Choose("modern-bistro", null, null, null, (_, _) => { })!.Typography);
    }

    [Fact]
    public void A_withdrawn_design_stays_for_the_menus_that_have_it()
    {
        var withdrawn = MenuDesigns.Latest("rustic-vintage")! with { Offered = false };

        Assert.False(withdrawn.IsAvailableTo(null)); // a menu in the standard look
        Assert.False(withdrawn.IsAvailableTo("modern-bistro"));
        Assert.True(withdrawn.IsAvailableTo("rustic-vintage"));
        Assert.Equal(Fingerprint(MenuDesigns.Latest("rustic-vintage")!), Fingerprint(withdrawn)); // not a change of the design
    }

    private static string Fingerprint(DesignTemplate t)
    {
        var parts = JsonSerializer.Serialize(new
        {
            t.Key, t.Version, t.Kind,
            Palettes = t.Palettes.Select(p => new { p.Key, Colors = p.Colors.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}") }),
            Options = t.OtherOptions.Select(o => new { o.Key, o.Values }),
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(parts)))[..32];
    }

    private static double Contrast(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(string color)
    {
        double Part(int at)
        {
            var v = int.Parse(color.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Part(1)) + (0.7152 * Part(3)) + (0.0722 * Part(5));
    }
}
