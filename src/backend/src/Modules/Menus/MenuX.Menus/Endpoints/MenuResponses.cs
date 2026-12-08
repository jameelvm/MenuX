using MenuX.Menus.Application;
using MenuX.Menus.Domain;
using MenuX.Menus.Infrastructure;

namespace MenuX.Menus.Endpoints;

public sealed record MenuPriceResponse(long Amount, string Currency);

/// <summary>A menu in the list (M1).</summary>
public sealed record MenuSummaryResponse(
    Guid Id, IReadOnlyDictionary<string, string> Name, string Status, IReadOnlyList<Guid> LocationIds, bool HasUnpublishedChanges,
    long DraftVersion, DateTimeOffset UpdatedAt)
{
    public static MenuSummaryResponse From(MenuHeader h) =>
        new(h.Id, h.Name, h.Status, h.LocationIds, h.HasUnpublishedChanges, h.DraftVersion, h.UpdatedAt);
}

public sealed record PlacementResponse(Guid ItemId, MenuPriceResponse? PriceOverride, bool Hidden, bool SoldOut);

public sealed record SectionResponse(
    Guid Id, IReadOnlyDictionary<string, string> Name, IReadOnlyDictionary<string, string> Description, bool Hidden, IReadOnlyList<PlacementResponse> Items);

/// <summary>
/// The whole draft of a menu, sections and items in display order. Send <c>draftVersion</c> back with every
/// change; a stale one returns <c>409</c> with <c>code = version_conflict</c> and <c>currentVersion</c> (T9).
/// Item details (names, prices, image) come from the catalog API by <c>itemId</c>.
/// </summary>
public sealed record MenuDraftResponse(
    Guid Id,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyDictionary<string, string> Description,
    string Status,
    IReadOnlyList<Guid> LocationIds,
    ScheduleDto? Schedule,
    bool HasUnpublishedChanges,
    long DraftVersion,
    IReadOnlyList<SectionResponse> Sections,
    DateTimeOffset UpdatedAt)
{
    public static MenuDraftResponse From(MenuDraft d) => new(
        d.Header.Id, d.Header.Name, d.Header.Description, d.Header.Status, d.Header.LocationIds, ToDto(d.Header.Schedule),
        d.Header.HasUnpublishedChanges, d.Version,
        [.. d.OrderedSections.Select(s => new SectionResponse(s.Id, s.Name, s.Description, s.Hidden,
            [.. d.ItemsOf(s.Id).Select(p => new PlacementResponse(
                p.ItemId, p.PriceOverride is { } price ? new MenuPriceResponse(price.Amount, price.Currency) : null, p.Hidden, p.SoldOut))]))],
        d.Header.UpdatedAt);

    private static ScheduleDto? ToDto(MenuSchedule? s) => s is null ? null : new ScheduleDto(
        [.. s.Weekly.Select(w => new WeeklyWindowDto(MenuStore.DayName(w.Day), MenuStore.Clock(w.Start), MenuStore.Clock(w.End)))],
        [.. s.DateOverrides.Select(o => new DateOverrideDto(
            o.From.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            o.To.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            o.Closed,
            [.. o.Windows.Select(w => new TimeWindowDto(MenuStore.Clock(w.Start), MenuStore.Clock(w.End)))]))]);
}

public sealed record MenuListResponse(IReadOnlyList<MenuSummaryResponse> Menus);

/// <summary>One placement of a catalog item: the menu and section that hold it, and its menu-specific settings.</summary>
public sealed record ItemPlacementResponse(
    Guid MenuId, IReadOnlyDictionary<string, string> MenuName, string MenuStatus, Guid SectionId,
    IReadOnlyDictionary<string, string> SectionName, MenuPriceResponse? PriceOverride, bool Hidden, bool SoldOut);

public sealed record ItemPlacementsResponse(IReadOnlyList<ItemPlacementResponse> Placements);
