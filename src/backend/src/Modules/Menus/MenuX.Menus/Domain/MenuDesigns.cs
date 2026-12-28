namespace MenuX.Menus.Domain;

/// <summary>
/// The design an owner chose for a menu (FR-MENU-13; doc 13 §1l): names from <see cref="MenuDesigns"/> only, never
/// colours, fonts, CSS or HTML. <see cref="Options"/> always holds every option of the template.
/// </summary>
public sealed record MenuDesign(string Template, int Version, IReadOnlyDictionary<string, string> Options);

/// <summary>A choice of a template; the first value is the default.</summary>
public sealed record DesignOption(string Key, IReadOnlyList<string> Values);

/// <summary>One set of colours. The names are the guest app's (<c>design.ts</c>); the values go into the published file.</summary>
public sealed record DesignPalette(string Key, IReadOnlyDictionary<string, string> Colors);

/// <summary>One released version of an approved template.</summary>
public sealed record DesignTemplate(
    string Key, int Version, string Kind, IReadOnlyList<DesignPalette> Palettes, IReadOnlyList<DesignOption> OtherOptions)
{
    public const string PaletteOption = "palette";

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
    /// The design for a choice, in the template's newest version; options that aren't named get their default. Null, with
    /// messages by field, if anything isn't on the approved list.
    /// </summary>
    public static MenuDesign? Choose(string? template, IReadOnlyDictionary<string, string>? options, Action<string, string> error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (Latest(template) is not { } found)
        {
            error("design.template", "Unknown design.");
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

        return valid
            ? new MenuDesign(found.Key, found.Version, found.Options.ToDictionary(o => o.Key, o => options.GetValueOrDefault(o.Key, o.Values[0]), StringComparer.Ordinal))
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
