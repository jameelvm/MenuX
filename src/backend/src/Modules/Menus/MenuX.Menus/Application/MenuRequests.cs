using System.Globalization;
using MenuX.Menus.Domain;
using MenuX.Menus.Infrastructure;
using MenuX.Tenancy.Contracts;

namespace MenuX.Menus.Application;

public sealed record MenuPriceDto(long? Amount, string? Currency);

/// <summary>Create a menu, or edit its header (<c>DraftVersion</c> required on edit).</summary>
public sealed record MenuRequest(Dictionary<string, string>? Name, Dictionary<string, string>? Description, long? DraftVersion);

/// <summary>Any change that only needs the loaded draft version (archive, restore, delete).</summary>
public sealed record DraftVersionRequest(long? DraftVersion);

public sealed record MenuLocationsRequest(List<Guid>? LocationIds, long? DraftVersion);

public sealed record WeeklyWindowDto(string? Day, string? Start, string? End);

public sealed record TimeWindowDto(string? Start, string? End);

public sealed record DateOverrideDto(string? From, string? To, bool? Closed, List<TimeWindowDto>? Windows);

public sealed record ScheduleDto(List<WeeklyWindowDto>? Weekly, List<DateOverrideDto>? DateOverrides);

/// <summary>Set or clear (<c>Schedule = null</c>: always available, D4-6 d) a menu's schedule.</summary>
public sealed record MenuScheduleRequest(ScheduleDto? Schedule, long? DraftVersion);

/// <summary>A design by the names of <c>GET /menus/designs</c>; options that aren't named get their default.</summary>
/// <param name="Typography">One of the design's font combinations; without it, the design's own fonts.</param>
public sealed record MenuDesignDto(string? Template, Dictionary<string, string>? Options, string? Typography = null);

/// <summary>Choose a menu's design, or go back to the standard look (<c>Design = null</c>).</summary>
public sealed record MenuDesignRequest(MenuDesignDto? Design, long? DraftVersion);

/// <summary>Add a section (appended unless <c>AfterSectionId</c>/<c>First</c> say otherwise) or edit one.</summary>
public sealed record SectionRequest(
    Dictionary<string, string>? Name, Dictionary<string, string>? Description, bool? Hidden, long? DraftVersion, Guid? AfterSectionId = null, bool? First = null);

/// <summary>Move a section: after <c>AfterSectionId</c>, or to the top when it is null.</summary>
public sealed record MoveSectionRequest(Guid? AfterSectionId, long? DraftVersion);

/// <summary>Place a catalog item in a section (appended unless <c>AfterItemId</c>/<c>First</c> say otherwise).</summary>
public sealed record PlacementRequest(
    Guid? ItemId, MenuPriceDto? PriceOverride, bool? Hidden, long? DraftVersion, Guid? AfterItemId = null, bool? First = null);

/// <summary>Edit a placement's menu-specific settings.</summary>
public sealed record PlacementSettingsRequest(MenuPriceDto? PriceOverride, bool? Hidden, long? DraftVersion);

/// <summary>Move a placement within its section or to another one: after <c>AfterItemId</c>, or to the top when it is null.</summary>
public sealed record MovePlacementRequest(Guid? ToSectionId, Guid? AfterItemId, long? DraftVersion);

/// <summary>Sold-out flag (D4-1): visible to guests after the next publish.</summary>
public sealed record SoldOutRequest(bool? SoldOut, long? DraftVersion);

/// <summary>
/// Menu input rules. Language and currency rules come from P14/U5 and FR-CAT-07, the 90-location limit
/// from F4 and the schedule rules from D4-6; the other limits are [D] (derived from the data model,
/// DynamoDB item and transaction sizes), not product rules.
/// </summary>
public sealed class MenuValidator(TenantProfile tenant)
{
    public const int MaxNameLength = 200;
    public const int MaxDescriptionLength = 2000;
    public const long MaxAmount = 99_999_999;

    /// <summary>F4 (approved 2026-12-06, D4-4).</summary>
    public const int MaxLocations = 90;

    /// <summary>[D] DynamoDB allows 100 actions per transaction; two are META and the header.</summary>
    public const int MaxItemsPerChange = 98;

    /// <summary>[D] Keeps the header item small.</summary>
    public const int MaxScheduleEntries = 50;

    private readonly Dictionary<string, string[]> _errors = new(StringComparer.Ordinal);

    public IDictionary<string, string[]> Errors => _errors;

    public bool IsValid => _errors.Count == 0;

    public void Error(string field, string message) => _errors[field] = [message];

    public long? DraftVersion(long? version)
    {
        if (version is null)
        {
            Error("draftVersion", "The draft version you loaded is required.");
        }

        return version;
    }

    public Dictionary<string, string>? Text(Dictionary<string, string>? values, string field, bool required, int maxLength)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (language, text) in values ?? [])
        {
            if (!tenant.SupportedLanguages.Contains(language, StringComparer.Ordinal))
            {
                Error(field, $"Language '{language}' is not one of the business's languages ({string.Join(", ", tenant.SupportedLanguages)}).");
                return null;
            }

            var trimmed = text?.Trim() ?? string.Empty;
            if (trimmed.Length > maxLength)
            {
                Error(field, $"At most {maxLength} characters per language.");
                return null;
            }

            if (trimmed.Length > 0)
            {
                result[language] = trimmed;
            }
        }

        if (required && !result.ContainsKey(tenant.DefaultLanguage))
        {
            Error(field, $"Required in the default language ({tenant.DefaultLanguage}).");
            return null;
        }

        return result;
    }

    /// <summary>Per-menu price override (U3/P12): the business's currency, whole minor units.</summary>
    public MenuPrice? Price(MenuPriceDto? price, string field)
    {
        if (price is null)
        {
            return null;
        }

        if (price.Amount is not long amount || amount is < 0 or > MaxAmount)
        {
            Error(field, $"amount: whole minor units, 0–{MaxAmount}.");
            return null;
        }

        var currency = string.IsNullOrWhiteSpace(price.Currency) ? tenant.Currency : price.Currency.Trim().ToUpperInvariant();
        if (currency != tenant.Currency)
        {
            Error(field, $"currency must be the business's currency ({tenant.Currency}).");
            return null;
        }

        return new MenuPrice(amount, currency);
    }

    public List<Guid>? Locations(List<Guid>? locationIds)
    {
        var ids = (locationIds ?? []).Distinct().ToList();
        if (ids.Contains(Guid.Empty))
        {
            Error("locationIds", "Invalid location ID.");
            return null;
        }

        if (ids.Count > MaxLocations)
        {
            Error("locationIds", $"A menu can be assigned to at most {MaxLocations} locations.");
            return null;
        }

        return ids;
    }

    /// <summary>
    /// FR-MENU-06 with the D4-6 rules: times are local to each location; a window whose end is before its
    /// start runs overnight; an override replaces the weekly windows on its dates and is either closed or
    /// has its own windows; no schedule (or an empty one) means always available. [D] A start equal to
    /// the end is rejected (ambiguous); overlapping overrides are rejected (which one applies would be
    /// unclear); without weekly windows the menu is available all day on days without an override.
    /// </summary>
    public MenuSchedule? Schedule(ScheduleDto? schedule)
    {
        if (schedule is null)
        {
            return null;
        }

        var weekly = new List<WeeklyWindow>();
        var weeklyInput = schedule.Weekly ?? [];
        var overridesInput = schedule.DateOverrides ?? [];
        if (weeklyInput.Count > MaxScheduleEntries || overridesInput.Count > MaxScheduleEntries)
        {
            Error("schedule", $"At most {MaxScheduleEntries} weekly windows and {MaxScheduleEntries} date overrides.");
            return null;
        }

        for (var i = 0; i < weeklyInput.Count; i++)
        {
            var w = weeklyInput[i];
            var field = $"schedule.weekly[{i}]";
            var day = w?.Day is { } d
                ? Enum.GetValues<DayOfWeek>().Where(x => string.Equals(MenuStore.DayName(x), d.Trim(), StringComparison.OrdinalIgnoreCase)).Cast<DayOfWeek?>().FirstOrDefault()
                : null;
            if (day is null)
            {
                Error(field, "day: mon, tue, wed, thu, fri, sat or sun.");
                continue;
            }

            if (Window(w!.Start, w.End, field) is { } window)
            {
                weekly.Add(new WeeklyWindow(day.Value, window.Start, window.End));
            }
        }

        var overrides = new List<DateOverride>();
        for (var i = 0; i < overridesInput.Count; i++)
        {
            var o = overridesInput[i];
            var field = $"schedule.dateOverrides[{i}]";
            if (!TryDate(o?.From, out var from) || !TryDate(o?.To, out var to) || to < from)
            {
                Error(field, "from and to: dates (yyyy-MM-dd), from on or before to.");
                continue;
            }

            var closed = o!.Closed ?? false;
            var windowsInput = o.Windows ?? [];
            if (closed == (windowsInput.Count > 0))
            {
                Error(field, "Either closed, or open with at least one window.");
                continue;
            }

            var windows = new List<TimeWindow>();
            for (var j = 0; j < windowsInput.Count; j++)
            {
                if (Window(windowsInput[j]?.Start, windowsInput[j]?.End, $"{field}.windows[{j}]") is { } window)
                {
                    windows.Add(window);
                }
            }

            overrides.Add(new DateOverride(from, to, closed, windows));
        }

        var sorted = overrides.OrderBy(o => o.From).ToList();
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].From <= sorted[i - 1].To)
            {
                Error("schedule.dateOverrides", $"Overrides must not overlap ({sorted[i - 1].From:yyyy-MM-dd}…{sorted[i - 1].To:yyyy-MM-dd} and {sorted[i].From:yyyy-MM-dd}…{sorted[i].To:yyyy-MM-dd}).");
                break;
            }
        }

        if (!IsValid)
        {
            return null;
        }

        return weekly.Count == 0 && overrides.Count == 0 ? null : new MenuSchedule(weekly, sorted);
    }

    private TimeWindow? Window(string? start, string? end, string field)
    {
        if (!TryClock(start, out var s) || !TryClock(end, out var e))
        {
            Error(field, "start and end: times (HH:mm, 00:00–23:59).");
            return null;
        }

        if (s == e)
        {
            Error(field, "start and end must differ (an end before the start means the window ends the next day).");
            return null;
        }

        return new TimeWindow(s, e);
    }

    private static bool TryClock(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private static bool TryDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
