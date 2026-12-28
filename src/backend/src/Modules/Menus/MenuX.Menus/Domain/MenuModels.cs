namespace MenuX.Menus.Domain;

/// <summary>
/// Menu status. [D] Week 4 has editing only: <c>draft</c> and <c>archived</c>. Whether a version is live is
/// owned by Publishing (<c>CURRENT</c>, ADR-10) from week 5; the header only mirrors it for display.
/// </summary>
public static class MenuStatus
{
    public const string Draft = "draft";
    public const string Archived = "archived";

    public static bool IsValid(string? status) => status is Draft or Archived;
}

/// <summary>Per-menu price override on a placement (U3/P12): the same <c>{amount, currency}</c> object as catalog prices.</summary>
public sealed record MenuPrice(long Amount, string Currency);

/// <summary>A time window, local to each assigned location. <c>End</c> before <c>Start</c> means it ends the next day (D4-6 b).</summary>
public sealed record TimeWindow(TimeOnly Start, TimeOnly End)
{
    public bool IsOvernight => End < Start;
}

/// <summary>A weekly window that starts on <see cref="Day"/>.</summary>
public sealed record WeeklyWindow(DayOfWeek Day, TimeOnly Start, TimeOnly End);

/// <summary>
/// A date-range override (D4-6 c): on <see cref="From"/>…<see cref="To"/> (inclusive) it replaces the weekly
/// windows; either closed or open during its own windows.
/// </summary>
public sealed record DateOverride(DateOnly From, DateOnly To, bool Closed, IReadOnlyList<TimeWindow> Windows);

/// <summary>
/// When a menu is offered (FR-MENU-06; D4-1, D4-6). Times are local to each assigned location
/// (<c>locations.timezone</c>). A menu without a schedule (<c>null</c>) is always available.
/// </summary>
public sealed record MenuSchedule(IReadOnlyList<WeeklyWindow> Weekly, IReadOnlyList<DateOverride> DateOverrides);

/// <summary>Menu header (doc 07 §3.2): lives in the tenant partition so listing menus is one query (M1).</summary>
public sealed record MenuHeader
{
    public required Guid Id { get; init; }

    public required IReadOnlyDictionary<string, string> Name { get; init; }

    public required IReadOnlyDictionary<string, string> Description { get; init; }

    public required string Status { get; init; }

    /// <summary>Assigned locations (FR-MENU-05; at most 90, F4). Takes effect at the next publish.</summary>
    public required IReadOnlyList<Guid> LocationIds { get; init; }

    public MenuSchedule? Schedule { get; init; }

    /// <summary>The chosen design (FR-MENU-13); null = the standard MenuX look.</summary>
    public MenuDesign? Design { get; init; }

    /// <summary>True once the draft differs from what was last published (set by every draft change).</summary>
    public bool HasUnpublishedChanges { get; init; }

    /// <summary>Mirror of <c>META.version</c>, the concurrency anchor for the whole menu (FR-MENU-09).</summary>
    public long DraftVersion { get; init; }

    /// <summary>
    /// Source changes (D5-2): only increases, by <c>ADD 1</c> on every draft edit and every catalog change
    /// event. Missing = 0. Read-only here: never written from this record (<see cref="Infrastructure.MenuStore.CounterAttributes"/>).
    /// </summary>
    public long ChangeSeq { get; init; }

    /// <summary>The <c>changeSeq</c> of the last publish or UNCHANGED that cleared the flag (D5-2). Missing = 0.</summary>
    public long PublishedChangeSeq { get; init; }

    /// <summary>The highest <c>CURRENT.pointerRevision</c> the Menus module has applied (D5-15). Missing = 0.</summary>
    public long PublicationRevision { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public Guid? CreatedBy { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public Guid? UpdatedBy { get; init; }
}

/// <summary>A section of a menu; ordered by <see cref="Rank"/> (fractional rank, ordinal comparison).</summary>
public sealed record MenuSection(
    Guid Id, IReadOnlyDictionary<string, string> Name, IReadOnlyDictionary<string, string> Description, bool Hidden, string Rank);

/// <summary>
/// A catalog item placed in a section (doc 07 §3.2): the item itself stays in Catalog; the placement holds
/// only menu-specific settings. One placement per item and section.
/// </summary>
public sealed record Placement(Guid SectionId, Guid ItemId, string Rank, MenuPrice? PriceOverride, bool Hidden, bool SoldOut);

/// <summary>The whole draft of one menu, read in one strongly consistent query (M2).</summary>
public sealed record MenuDraft(MenuHeader Header, long Version, IReadOnlyList<MenuSection> Sections, IReadOnlyList<Placement> Placements)
{
    public IEnumerable<MenuSection> OrderedSections => Sections.OrderBy(s => s.Rank, StringComparer.Ordinal);

    public IEnumerable<Placement> ItemsOf(Guid sectionId) =>
        Placements.Where(p => p.SectionId == sectionId).OrderBy(p => p.Rank, StringComparer.Ordinal);
}
