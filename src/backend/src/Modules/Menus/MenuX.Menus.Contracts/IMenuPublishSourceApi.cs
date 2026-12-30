namespace MenuX.Menus.Contracts;

/// <summary>
/// The draft of one menu as one consistent state, for the publish build (D5-2, D5-16; doc 04 §4.1). Used by
/// Publishing; Publishing never reads or writes the Menus table itself.
/// </summary>
public interface IMenuPublishSourceApi
{
    /// <summary>
    /// Reads <c>META</c> → header → every page of the menu → <c>META</c>, strongly consistent, for the current
    /// tenant; retries while the draft changes, at most 3 attempts. <see cref="MenuPublishSourceOutcome.Found"/>
    /// only for one draft state: never a mix of two. <see cref="MenuPublishSource.SourceChangeSeq"/> is taken
    /// from the header in this read, so a caller that reads catalog data afterwards captured it first.
    /// </summary>
    Task<MenuPublishSourceResult> ReadForPublishAsync(Guid menuId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The publish request's checks (D5-18): <c>META</c> → header → <c>META</c>, strongly consistent, for the
    /// current tenant; draft version, status and locations of one state (retried like
    /// <see cref="ReadForPublishAsync"/>, at most 3 attempts).
    /// </summary>
    Task<MenuPublishHeaderResult> ReadHeaderForPublishAsync(Guid menuId, CancellationToken cancellationToken = default);

    /// <summary>Every menu of the current tenant, archived ones included.</summary>
    Task<IReadOnlyList<Guid>> ListMenuIdsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// A design that isn't saved yet, for the preview (MB-8), checked like a save: null if the template, an option, a
    /// value or the font combination isn't on the approved list.
    /// </summary>
    MenuPublishDesign? ResolveDesign(string templateKey, IReadOnlyDictionary<string, string> options, string? typography);
}

/// <summary>Status values of <see cref="MenuPublishHeader.Status"/> and <see cref="MenuPublishSource.Status"/>.</summary>
public static class MenuPublishStatuses
{
    public const string Draft = "draft";
    public const string Archived = "archived";
}

public sealed record MenuPublishHeader(Guid MenuId, long DraftVersion, string Status, IReadOnlyList<Guid> LocationIds);

public sealed record MenuPublishHeaderResult(MenuPublishSourceOutcome Outcome, MenuPublishHeader? Header);

public enum MenuPublishSourceOutcome
{
    Found,
    NotFound,

    /// <summary>The draft changed during every attempt; retry later.</summary>
    Unstable,
}

public sealed record MenuPublishSourceResult(MenuPublishSourceOutcome Outcome, MenuPublishSource? Source);

/// <summary>One consistent draft state.</summary>
/// <param name="DraftVersion">The draft's <c>META.version</c>, equal at the start and end of the read.</param>
/// <param name="SourceChangeSeq">The header's <c>changeSeq</c> from this read (missing = 0), D5-2.</param>
public sealed record MenuPublishSource(
    Guid MenuId,
    long DraftVersion,
    long SourceChangeSeq,
    string Status,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyDictionary<string, string> Description,
    IReadOnlyList<Guid> LocationIds,
    MenuPublishSchedule? Schedule,
    IReadOnlyList<MenuPublishSection> Sections,
    IReadOnlyList<MenuPublishPlacement> Placements,
    MenuPublishDesign? Design = null);

/// <summary>
/// The menu's design, ready for the published file (MB-6): the approved names and the final colours. Null = the standard look.
/// </summary>
/// <param name="Kind"><c>classic</c> (no food photos) or <c>visual</c>.</param>
public sealed record MenuPublishDesign(
    string Template, int Version, string Kind, IReadOnlyDictionary<string, string> Options, IReadOnlyDictionary<string, string> Colors,
    MenuPublishTypography? Typography = null);

/// <summary>The approved font combination of a design.</summary>
/// <param name="IsOwn">The fonts of the design's own stylesheet: a guest needs no further file.</param>
public sealed record MenuPublishTypography(string Key, int Version, bool IsOwn);

/// <summary>A section; <see cref="Rank"/> orders sections (ordinal).</summary>
public sealed record MenuPublishSection(
    Guid Id, IReadOnlyDictionary<string, string> Name, IReadOnlyDictionary<string, string> Description, bool Hidden, string Rank);

/// <summary>A placed catalog item; <see cref="Rank"/> orders items within their section (ordinal).</summary>
public sealed record MenuPublishPlacement(
    Guid SectionId, Guid ItemId, string Rank, MenuPublishPrice? PriceOverride, bool Hidden, bool SoldOut);

public sealed record MenuPublishPrice(long Amount, string Currency);

/// <summary>When the menu is offered (D4-6); times are local to each assigned location. Null schedule = always.</summary>
public sealed record MenuPublishSchedule(IReadOnlyList<MenuPublishWeeklyWindow> Weekly, IReadOnlyList<MenuPublishDateOverride> DateOverrides);

public sealed record MenuPublishWeeklyWindow(DayOfWeek Day, TimeOnly Start, TimeOnly End);

public sealed record MenuPublishDateOverride(DateOnly From, DateOnly To, bool Closed, IReadOnlyList<MenuPublishTimeWindow> Windows);

public sealed record MenuPublishTimeWindow(TimeOnly Start, TimeOnly End);
