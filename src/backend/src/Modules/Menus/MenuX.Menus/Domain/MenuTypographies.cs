namespace MenuX.Menus.Domain;

/// <summary>The font combination an owner chose with a design: a name from <see cref="MenuTypographies"/>, never a font, address or CSS.</summary>
public sealed record MenuTypography(string Key, int Version);

/// <summary>One released version of an approved font combination, for one template.</summary>
/// <param name="IsOwn">The fonts of the template's own stylesheet: a guest needs no further file.</param>
public sealed record TypographyCombination(string Key, int Version, string Template, bool IsOwn = false);

/// <summary>
/// Every approved font combination (doc 13 §1l); the first of a template is the default for a new choice. The fonts, for
/// English and Arabic, are in the guest app: <c>designs/type/{key}-{version}.scss</c>. <b>A released version is never
/// changed or removed</b> (as MB-7): a correction or a new look is the next version. A menu without a combination keeps
/// the template's own fonts, so menus from before combinations existed never change.
/// </summary>
public static class MenuTypographies
{
    public static IReadOnlyList<TypographyCombination> All { get; } =
    [
        new("cafe-sign", 1, "modern-bistro"),
        new("soft-bistro", 1, "modern-bistro", IsOwn: true),
        new("garden-classic", 1, "garden-fresh", IsOwn: true),
        new("fresh-market", 1, "garden-fresh"),
        new("trattoria", 1, "rustic-bistro"),
        new("country-table", 1, "rustic-bistro", IsOwn: true),
        new("elegant-heritage", 1, "classic-heritage"),
        new("heritage", 1, "classic-heritage", IsOwn: true),
        new("pure", 1, "modern-minimal", IsOwn: true),
        new("gallery", 1, "modern-minimal"),
        new("old-paper", 1, "rustic-vintage", IsOwn: true),
        new("printing-press", 1, "rustic-vintage"),
        new("calligrapher", 1, "contemporary-arabic"),
        new("palace", 1, "contemporary-arabic", IsOwn: true),
        new("luxury-editorial", 1, "dark-elegance"),
        new("golden-age", 1, "dark-elegance", IsOwn: true),
    ];

    /// <summary>The template's combinations, each in its newest version.</summary>
    public static IReadOnlyList<TypographyCombination> For(string template) =>
        [.. All.Where(c => c.Template == template).GroupBy(c => c.Key).Select(g => g.MaxBy(c => c.Version)!)];

    /// <summary>The version a menu was saved with. It always exists, because released versions stay in <see cref="All"/>.</summary>
    public static TypographyCombination Of(MenuTypography typography)
    {
        ArgumentNullException.ThrowIfNull(typography);
        return All.SingleOrDefault(c => c.Key == typography.Key && c.Version == typography.Version)
            ?? throw new InvalidOperationException($"Font combination {typography.Key} version {typography.Version} was removed; released versions must stay.");
    }
}
