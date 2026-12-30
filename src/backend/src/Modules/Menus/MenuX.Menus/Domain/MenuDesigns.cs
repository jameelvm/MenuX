namespace MenuX.Menus.Domain;

/// <summary>
/// The design an owner chose for a menu (FR-MENU-13; doc 13 §1l): names from <see cref="MenuDesigns"/> only, never
/// colours, fonts, CSS or HTML. <see cref="Options"/> always holds every option of the template.
/// </summary>
public sealed record MenuDesign(string Template, int Version, IReadOnlyDictionary<string, string> Options)
{
    /// <summary>The font combination; null = the template's own fonts.</summary>
    public MenuTypography? Typography { get; init; }
}

/// <summary>A choice of a template; the first value is the default.</summary>
public sealed record DesignOption(string Key, IReadOnlyList<string> Values);

/// <summary>One set of colours. The names are the guest app's (<c>design.ts</c>); the values go into the published file.</summary>
public sealed record DesignPalette(string Key, IReadOnlyDictionary<string, string> Colors);

/// <summary>One released version of an approved template.</summary>
public sealed record DesignTemplate(
    string Key, int Version, string Kind, IReadOnlyList<DesignPalette> Palettes, IReadOnlyList<DesignOption> OtherOptions)
{
    public const string PaletteOption = "palette";

    /// <summary>
    /// False withdraws the template: only menus saved with it may still choose it, everything published stays. Set it on
    /// the newest version, and never take an entry off the list instead (MB-7).
    /// </summary>
    public bool Offered { get; init; } = true;

    public bool IsAvailableTo(string? savedTemplate) => Offered || Key == savedTemplate;

    /// <summary>Every choice, the palette first.</summary>
    public IReadOnlyList<DesignOption> Options => [new(PaletteOption, [.. Palettes.Select(p => p.Key)]), .. OtherOptions];

    public IReadOnlyDictionary<string, string> ColorsOf(MenuDesign design)
    {
        ArgumentNullException.ThrowIfNull(design);
        return Palettes.Single(p => p.Key == design.Options[PaletteOption]).Colors;
    }
}

/// <summary>
/// Every approved menu design (MB-3, MB-5). <b>A released version is never changed or removed</b> (MB-7): published and
/// restorable menus use it, and drafts store its version. A new look is a new entry with the next version, and a
/// stylesheet <c>designs/{key}-{version}.scss</c> in the guest app. No design = the standard MenuX look.
/// </summary>
public static class MenuDesigns
{
    /// <summary>Typography-led: food photos aren't shown.</summary>
    public const string Classic = "classic";

    /// <summary>Photo-led.</summary>
    public const string Visual = "visual";

    public static IReadOnlyList<DesignTemplate> All { get; } =
    [
        new("classic-heritage", 1, Classic,
            [
                new("burgundy", Colors("#fbf3e6", "#fffaf1", "#dccbab", "#2a1a16", "#65524a", "#6b1420", "#6b1420", "#3f5a24", "#f4e7ce", "#7d8a4e")),
                new("olive", Colors("#f6f3e6", "#fdfbf2", "#d3cdae", "#22261a", "#555a46", "#3f5224", "#3f5224", "#3f5224", "#ebe8d0", "#7a8650")),
            ],
            [new("ornament", ["olive", "none"]), new("price", ["plain", "dotted"])]),
        new("garden-fresh", 1, Visual,
            [
                new("garden", Dark("#20211d", "#243620", "#f8f1e2", Colors("#f7f2e8", "#fffdf8", "#ddd5c4", "#1e211b", "#55584c", "#2b4a30", "#1f2b1d", "#2f6228", "#efe6d3", "#d29a2e"))),
                new("tomato", Dark("#2a1d1a", "#6b2418", "#fdf2e6", Colors("#faf2ea", "#fffcf8", "#e5d5c6", "#261b18", "#62514a", "#8c2a1c", "#3a1a14", "#2f6228", "#f5e6d6", "#d29a2e"))),
            ],
            // photos: one large photo per section, or a small one at each dish.
            [new("photos", ["section", "dishes"]), new("ornament", ["leaves", "none"])]),
        new("modern-minimal", 1, Classic,
            [
                new("sage", Colors("#f8f8f5", "#ffffff", "#cfd5cb", "#1f2622", "#575f59", "#3f5a45", "#31473a", "#35583c", "#eceee6", "#a9ba9f")),
                new("clay", Colors("#faf7f4", "#ffffff", "#e0d3c9", "#2a211d", "#635650", "#8a4a36", "#6f3a2a", "#4b5a2c", "#f2e9e2", "#dcb5a2")),
                new("sea", Colors("#f6f8f9", "#ffffff", "#cbd6db", "#1d262b", "#545f66", "#2c5a70", "#234a5d", "#2f5a45", "#e7eef1", "#a5c0cc")),
            ],
            [new("ornament", ["circles", "none"])]),
        new("rustic-vintage", 1, Classic,
            [
                new("brick", Colors("#f3e6cd", "#fbf3e2", "#d6bf98", "#3a2118", "#674636", "#86301f", "#7a2a1c", "#4a5522", "#e9d8b6", "#8a6242")),
                new("walnut", Colors("#f1e7d5", "#faf4e8", "#d2c1a4", "#2e221a", "#5f4d40", "#5b3b27", "#523422", "#4a5522", "#e7dabf", "#80654c")),
                new("vine", Colors("#f0e9d2", "#faf6e6", "#cdc49e", "#28261a", "#57533e", "#4c5628", "#434c23", "#434c23", "#e5dcba", "#7c6e48")),
            ],
            [new("ornament", ["countryside", "none"])]),
        new("contemporary-arabic", 1, Classic,
            [
                new("teal", Dark("#0d3f45", "#0b353b", "#f8f0dc", Colors("#faf4e7", "#fffdf7", "#dccfae", "#1b2a2c", "#55605c", "#0f4a50", "#0f4a50", "#3f5a24", "#efe4c8", "#b78a49"))),
                new("midnight", Dark("#1b2947", "#16223c", "#f6efdf", Colors("#f8f4ea", "#fffdf8", "#d8cfb6", "#1e2433", "#575c69", "#24365c", "#24365c", "#3f5a24", "#ece4cf", "#b78a49"))),
                new("pomegranate", Dark("#571a27", "#4a1520", "#faeedc", Colors("#fbf4e8", "#fffdf8", "#e0cfb2", "#2b1b1c", "#65524f", "#6b2030", "#6b2030", "#3f5a24", "#f2e4cb", "#b78a49"))),
            ],
            [new("ornament", ["arch", "none"])]),
        new("dark-elegance", 1, Classic,
            [
                new("gold", Colors("#0f0e0d", "#1a1816", "#3a3328", "#f4ede0", "#c5bbaa", "#7d5a1e", "#e0b96f", "#a5cba0", "#241e14", "#c79a4b")),
                new("silver", Colors("#0f1113", "#1a1d20", "#353b41", "#f0f2f4", "#b9c0c7", "#4a545f", "#d6dbe0", "#a5cba0", "#1d2226", "#a3aab2")),
                new("copper", Colors("#120e0d", "#1e1816", "#40312b", "#f6ece7", "#c9b8b0", "#85503c", "#e8b59d", "#a5cba0", "#281c17", "#c08a70")),
            ],
            [new("ornament", ["frame", "none"])]),
        new("modern-bistro", 1, Visual,
            [
                new("green", Dark("#1d3a2f", "#16302a", "#fbf4e4", Colors("#faf5ea", "#ffffff", "#e3dccb", "#1b2620", "#58625b", "#1d3a2f", "#1d3a2f", "#2f6228", "#efe8d6", "#d6a85f"))),
                new("navy", Dark("#1f3050", "#182743", "#f8f3e7", Colors("#f8f5ee", "#ffffff", "#dfdacd", "#1c2430", "#586070", "#1f3050", "#1f3050", "#2f6228", "#ebe7db", "#d6a85f"))),
                new("terracotta", Dark("#8a3c26", "#75301d", "#fdf3e8", Colors("#fbf4ec", "#ffffff", "#e8d8c9", "#2b1e19", "#65544c", "#8a3c26", "#7c3420", "#3f5a24", "#f4e6d8", "#d6a85f"))),
            ],
            // photos: a large card for every dish, or a small photo beside it.
            [new("photos", ["cards", "small"]), new("ornament", ["awning", "none"])]),
        new("rustic-bistro", 1, Visual,
            [
                new("wine", Dark("#4f151a", "#3a4123", "#fbf1df", Colors("#f7ecd8", "#fdf6e8", "#dcc9a8", "#2a1c16", "#5f4d40", "#6a1f24", "#5a1a1e", "#4a5320", "#efdfc3", "#b07f45"))),
                new("walnut", Dark("#46301f", "#27413a", "#f9f0df", Colors("#f6eee0", "#fcf7ec", "#d9cbb2", "#261d16", "#5b4e42", "#5c3d24", "#4a2f1b", "#2f5145", "#ecdfc8", "#ae8148"))),
                new("navy", Dark("#233049", "#561c22", "#f8f1e3", Colors("#f6efe1", "#fcf8ee", "#d6cbb6", "#1e2028", "#555059", "#2a3a58", "#233049", "#45521f", "#ebe1cd", "#b08648"))),
            ],
            // photos: sections take turns, one large photo or one at each dish; or a small photo beside every dish.
            [new("photos", ["mixed", "beside"]), new("ornament", ["leaves", "none"])]),
    ];

    /// <summary>The newest version of a template, or null if there is no such template.</summary>
    public static DesignTemplate? Latest(string? key) => All.Where(t => t.Key == key).MaxBy(t => t.Version);

    /// <summary>The version a menu was saved with. It always exists, because released versions stay in <see cref="All"/>.</summary>
    public static DesignTemplate Of(MenuDesign design)
    {
        ArgumentNullException.ThrowIfNull(design);
        return All.SingleOrDefault(t => t.Key == design.Template && t.Version == design.Version)
            ?? throw new InvalidOperationException($"Design {design.Template} version {design.Version} was removed; released versions must stay (MB-7).");
    }

    /// <summary>
    /// The design for a choice, in the newest version of the template and of the font combination; options that aren't
    /// named get their default, and no combination means the template's own fonts. Null, with messages by field, if
    /// anything isn't on the approved list, or was withdrawn and isn't the template the menu is saved with.
    /// </summary>
    public static MenuDesign? Choose(
        string? template, IReadOnlyDictionary<string, string>? options, string? typography, string? savedTemplate, Action<string, string> error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (Latest(template) is not { } found)
        {
            error("design.template", "Unknown design.");
            return null;
        }

        if (!found.IsAvailableTo(savedTemplate))
        {
            error("design.template", "This design is no longer offered.");
            return null;
        }

        options ??= new Dictionary<string, string>();
        var valid = true;
        foreach (var (key, value) in options)
        {
            if (found.Options.FirstOrDefault(o => o.Key == key)?.Values.Contains(value, StringComparer.Ordinal) != true)
            {
                error("design.options", "Unknown option or value for this design.");
                valid = false;
            }
        }

        var fonts = typography is null ? null : MenuTypographies.For(found.Key).FirstOrDefault(c => c.Key == typography);
        if (typography is not null && fonts is null)
        {
            error("design.typography", "Unknown fonts for this design.");
            valid = false;
        }

        return valid
            ? new MenuDesign(found.Key, found.Version, found.Options.ToDictionary(o => o.Key, o => options.GetValueOrDefault(o.Key, o.Values[0]), StringComparer.Ordinal))
            {
                Typography = fonts is null ? null : new MenuTypography(fonts.Key, fonts.Version),
            }
            : null;
    }

    private static Dictionary<string, string> Colors(
        string background, string surface, string line, string text, string muted, string brand, string heading, string extra, string note, string ornament) =>
        new(StringComparer.Ordinal)
        {
            ["background"] = background,
            ["surface"] = surface,
            ["line"] = line,
            ["text"] = text,
            ["muted"] = muted,
            ["brand"] = brand, // buttons, with white text
            ["heading"] = heading,
            ["extra"] = extra, // dietary labels, extras
            ["note"] = note,
            ["ornament"] = ornament, // decoration only
        };

    /// <summary>For designs with a dark header and dark sections: their colours, and the text on both.</summary>
    private static Dictionary<string, string> Dark(string header, string panel, string onDark, Dictionary<string, string> colors) =>
        new(colors, StringComparer.Ordinal) { ["header"] = header, ["panel"] = panel, ["onDark"] = onDark };
}
