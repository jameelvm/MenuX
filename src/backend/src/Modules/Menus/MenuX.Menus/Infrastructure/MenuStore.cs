using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Tenancy;
using MenuX.Menus.Domain;
using Microsoft.Extensions.Options;

namespace MenuX.Menus.Infrastructure;

/// <summary>
/// Menu Authoring persistence (doc 07 §3.2, patterns M1–M6). Keys always come from
/// <see cref="ITenantContext"/>; reads use the SDK directly (strongly consistent, so editors see their own
/// save), writes are prepared through <see cref="DynamoItemWriter"/> (ADR-09) and committed by the service
/// in one transaction with the <c>META</c> version check (M3).
/// </summary>
public sealed class MenuStore(IAmazonDynamoDB dynamo, DynamoItemWriter writer, IOptions<DynamoOptions> options, ITenantContext tenant)
{
    private const string MenuPrefix = "MENU";
    private const string MetaSk = "META";
    private const string SectionPrefix = "SEC";
    private const string PlacementPrefix = "PLC";

    private string TableName => options.Value.TableName(MenusTable.Name);

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Menu access needs a tenant context.");

    private string Root => DynamoKeys.TenantPartition(TenantId);

    // ---------------------------------------------------------------- catalog change events (F3)

    /// <summary>
    /// Sets <c>hasUnpublishedChanges = true</c> on an existing menu header; false if the menu doesn't exist
    /// (never creates one: the writer's update requires the item to exist). Doesn't touch <c>META</c> or
    /// <c>draftVersion</c>: a catalog change isn't a draft edit, so it never causes a version conflict for
    /// an editor. Setting a flag to true is idempotent and order-independent.
    /// </summary>
    public async Task<bool> MarkUnpublishedAsync(Guid menuId, CancellationToken ct)
    {
        try
        {
            await writer.ExecuteAsync(
                writer.Update(MenusTable.Name, HeaderKey(menuId), new DynamoUpdate().Set("hasUnpublishedChanges", new AttributeValue { BOOL = true })), ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- reads

    /// <summary>
    /// M6: the menus that place any of <paramref name="itemIds"/> (GSI1 on placements, eventually
    /// consistent: a placement written a moment ago already flagged its menu through M3).
    /// </summary>
    public async Task<IReadOnlySet<Guid>> MenusUsingItemsAsync(IEnumerable<Guid> itemIds, CancellationToken ct)
    {
        var menus = new HashSet<Guid>();
        foreach (var itemId in itemIds.Distinct())
        {
            Dictionary<string, AttributeValue>? start = null;
            do
            {
                var page = await dynamo.QueryAsync(new QueryRequest
                {
                    TableName = TableName,
                    IndexName = DynamoKeys.Gsi1Index,
                    KeyConditionExpression = "#p = :p",
                    ExpressionAttributeNames = new Dictionary<string, string> { ["#p"] = DynamoKeys.Gsi1Pk },
                    ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":p"] = new(ItemPartition(itemId)) },
                    ExclusiveStartKey = start,
                }, ct).ConfigureAwait(false);
                foreach (var item in page.Items ?? [])
                {
                    // GSI1SK = M#{menuId}#{sectionId}
                    menus.Add(Guid.Parse(item[DynamoKeys.Gsi1Sk].S.Split('#')[1]));
                }

                start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
            }
            while (start is not null);
        }

        return menus;
    }

    /// <summary>M1: all menu headers of the tenant (a small set).</summary>
    public async Task<IReadOnlyList<MenuHeader>> ListAsync(CancellationToken ct)
    {
        var items = await QueryAllAsync(Root, MenuPrefix + "#", ct).ConfigureAwait(false);
        return [.. items.Select(ToHeader)];
    }

    public async Task<MenuHeader?> GetHeaderAsync(Guid menuId, CancellationToken ct)
    {
        var response = await dynamo.GetItemAsync(new GetItemRequest { TableName = TableName, Key = ToKeyMap(HeaderKey(menuId)), ConsistentRead = true }, ct)
            .ConfigureAwait(false);
        return response.Item is { Count: > 0 } item ? ToHeader(item) : null;
    }

    /// <summary>M2: header + META + all sections and placements; null if the menu doesn't exist.</summary>
    public async Task<MenuDraft?> GetDraftAsync(Guid menuId, CancellationToken ct)
    {
        var header = await GetHeaderAsync(menuId, ct).ConfigureAwait(false);
        if (header is null)
        {
            return null;
        }

        var items = await QueryAllAsync(MenuPartition(menuId), null, ct).ConfigureAwait(false);
        long version = 0;
        var sections = new List<MenuSection>();
        var placements = new List<Placement>();
        foreach (var item in items)
        {
            var sk = item[DynamoKeys.Sk].S;
            if (sk == MetaSk)
            {
                version = ReadLong(item[DynamoKeys.Version]);
            }
            else if (sk.StartsWith(SectionPrefix + "#", StringComparison.Ordinal))
            {
                sections.Add(ToSection(item));
            }
            else if (sk.StartsWith(PlacementPrefix + "#", StringComparison.Ordinal))
            {
                placements.Add(ToPlacement(item));
            }
        }

        return new MenuDraft(header, version, sections, placements);
    }

    // ---------------------------------------------------------------- prepared writes

    /// <summary>A new menu: header and META (version 1) together.</summary>
    public IReadOnlyList<DynamoWrite> CreateMenu(MenuHeader header) =>
    [
        writer.Create(MenusTable.Name, HeaderKey(header.Id), HeaderAttributes(header)),
        writer.Create(MenusTable.Name, MetaKey(header.Id), new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("META"),
            ["menuId"] = new(header.Id.ToString("D")),
        }),
    ];

    /// <summary>M3: the menu-level optimistic lock — fails unless <c>META.version</c> is still <paramref name="expectedVersion"/>; increments it.</summary>
    public DynamoWrite BumpMeta(Guid menuId, long expectedVersion, DateTimeOffset now) =>
        writer.Update(MenusTable.Name, MetaKey(menuId), new DynamoUpdate().Set("updatedAt", Time(now)), expectedVersion);

    /// <summary>The header after a draft change: content, <c>draftVersion</c> mirror and <c>hasUnpublishedChanges</c>.</summary>
    public DynamoWrite UpdateHeader(MenuHeader header)
    {
        var update = new DynamoUpdate();
        foreach (var (name, value) in HeaderAttributes(header).Where(a => a.Key is not ("entity" or "id" or "createdAt" or "createdBy")))
        {
            update.Set(name, value);
        }

        if (header.Schedule is null)
        {
            update.Remove("schedule");
        }

        if (header.UpdatedBy is null)
        {
            update.Remove("updatedBy");
        }

        return writer.Update(MenusTable.Name, HeaderKey(header.Id), update);
    }

    public DynamoWrite AssignLocation(Guid menuId, Guid locationId) =>
        writer.Create(MenusTable.Name, LocationKey(menuId, locationId), new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("LOCMENU"),
            ["menuId"] = new(menuId.ToString("D")),
            ["locationId"] = new(locationId.ToString("D")),
        });

    public DynamoWrite UnassignLocation(Guid menuId, Guid locationId) => writer.Delete(MenusTable.Name, LocationKey(menuId, locationId));

    public DynamoWrite CreateSection(Guid menuId, MenuSection section) =>
        writer.Create(MenusTable.Name, SectionKey(menuId, section.Id), SectionAttributes(section));

    public DynamoWrite UpdateSection(Guid menuId, MenuSection section)
    {
        var update = new DynamoUpdate();
        foreach (var (name, value) in SectionAttributes(section).Where(a => a.Key is not ("entity" or "id")))
        {
            update.Set(name, value);
        }

        return writer.Update(MenusTable.Name, SectionKey(menuId, section.Id), update);
    }

    public DynamoWrite DeleteSection(Guid menuId, Guid sectionId) => writer.Delete(MenusTable.Name, SectionKey(menuId, sectionId));

    public DynamoWrite CreatePlacement(Guid menuId, Placement placement) =>
        writer.Create(MenusTable.Name, PlacementKey(menuId, placement.SectionId, placement.ItemId), PlacementAttributes(menuId, placement));

    public DynamoWrite UpdatePlacement(Guid menuId, Placement placement)
    {
        var update = new DynamoUpdate();
        foreach (var (name, value) in PlacementAttributes(menuId, placement).Where(a => a.Key is not ("entity" or "menuId" or "sectionId" or "itemId")))
        {
            update.Set(name, value);
        }

        if (placement.PriceOverride is null)
        {
            update.Remove("priceOverride");
        }

        return writer.Update(MenusTable.Name, PlacementKey(menuId, placement.SectionId, placement.ItemId), update);
    }

    public DynamoWrite DeletePlacement(Guid menuId, Guid sectionId, Guid itemId) =>
        writer.Delete(MenusTable.Name, PlacementKey(menuId, sectionId, itemId));

    public Task CommitAsync(IReadOnlyList<DynamoWrite> writes, CancellationToken ct) => writer.TransactAsync(writes, cancellationToken: ct);

    // ---------------------------------------------------------------- keys

    private DynamoItemKey HeaderKey(Guid menuId) => new(Root, DynamoKeys.Key(MenuPrefix, menuId.ToString("D")));

    private DynamoItemKey LocationKey(Guid menuId, Guid locationId) => new(Root, DynamoKeys.Key("LOCMENU", locationId.ToString("D"), menuId.ToString("D")));

    private string MenuPartition(Guid menuId) => $"{Root}#{DynamoKeys.Key("M", menuId.ToString("D"))}";

    private DynamoItemKey MetaKey(Guid menuId) => new(MenuPartition(menuId), MetaSk);

    private DynamoItemKey SectionKey(Guid menuId, Guid sectionId) => new(MenuPartition(menuId), DynamoKeys.Key(SectionPrefix, sectionId.ToString("D")));

    private DynamoItemKey PlacementKey(Guid menuId, Guid sectionId, Guid itemId) =>
        new(MenuPartition(menuId), DynamoKeys.Key(PlacementPrefix, sectionId.ToString("D"), itemId.ToString("D")));

    /// <summary>M6: the placements of one catalog item across menus (GSI1).</summary>
    private string ItemPartition(Guid itemId) => $"{Root}#{DynamoKeys.Key("I", itemId.ToString("D"))}";

    private static Dictionary<string, AttributeValue> ToKeyMap(DynamoItemKey key) => new(StringComparer.Ordinal)
    {
        [DynamoKeys.Pk] = new(key.Pk),
        [DynamoKeys.Sk] = new(key.Sk),
    };

    private async Task<List<Dictionary<string, AttributeValue>>> QueryAllAsync(string pk, string? skPrefix, CancellationToken ct)
    {
        var items = new List<Dictionary<string, AttributeValue>>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var names = new Dictionary<string, string>(StringComparer.Ordinal) { ["#pk"] = DynamoKeys.Pk };
            var values = new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":pk"] = new(pk) };
            var condition = "#pk = :pk";
            if (skPrefix is not null)
            {
                names["#sk"] = DynamoKeys.Sk;
                values[":prefix"] = new(skPrefix);
                condition += " AND begins_with(#sk, :prefix)";
            }

            var page = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = TableName,
                KeyConditionExpression = condition,
                ExpressionAttributeNames = names,
                ExpressionAttributeValues = values,
                ExclusiveStartKey = start,
                ConsistentRead = true,
            }, ct).ConfigureAwait(false);
            items.AddRange(page.Items ?? []);
            start = page.LastEvaluatedKey is { Count: > 0 } last ? last : null;
        }
        while (start is not null);

        return items;
    }

    // ---------------------------------------------------------------- mapping

    private static Dictionary<string, AttributeValue> HeaderAttributes(MenuHeader h)
    {
        var attributes = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("MENU"),
            ["id"] = new(h.Id.ToString("D")),
            ["name"] = Text(h.Name),
            ["description"] = Text(h.Description),
            ["status"] = new(h.Status),
            ["locationIds"] = new() { L = [.. h.LocationIds.Select(l => new AttributeValue(l.ToString("D")))] },
            ["hasUnpublishedChanges"] = new() { BOOL = h.HasUnpublishedChanges },
            ["draftVersion"] = Number(h.DraftVersion),
            ["createdAt"] = Time(h.CreatedAt),
            ["updatedAt"] = Time(h.UpdatedAt),
        };
        if (h.CreatedBy is { } c)
        {
            attributes["createdBy"] = new(c.ToString("D"));
        }

        if (h.UpdatedBy is { } u)
        {
            attributes["updatedBy"] = new(u.ToString("D"));
        }

        if (h.Schedule is { } schedule)
        {
            attributes["schedule"] = Schedule(schedule);
        }

        return attributes;
    }

    private static MenuHeader ToHeader(Dictionary<string, AttributeValue> a) => new()
    {
        Id = Guid.Parse(a["id"].S),
        Name = ReadText(a["name"]),
        Description = a.TryGetValue("description", out var d) ? ReadText(d) : new Dictionary<string, string>(),
        Status = a["status"].S,
        LocationIds = [.. (a.GetValueOrDefault("locationIds")?.L ?? []).Select(v => Guid.Parse(v.S))],
        Schedule = a.TryGetValue("schedule", out var s) ? ReadSchedule(s) : null,
        HasUnpublishedChanges = a.GetValueOrDefault("hasUnpublishedChanges")?.BOOL ?? false,
        DraftVersion = a.TryGetValue("draftVersion", out var v) ? ReadLong(v) : 1,
        CreatedAt = ReadTime(a["createdAt"]),
        CreatedBy = a.GetValueOrDefault("createdBy")?.S is { } cb ? Guid.Parse(cb) : null,
        UpdatedAt = ReadTime(a["updatedAt"]),
        UpdatedBy = a.GetValueOrDefault("updatedBy")?.S is { } ub ? Guid.Parse(ub) : null,
    };

    private static Dictionary<string, AttributeValue> SectionAttributes(MenuSection s) => new(StringComparer.Ordinal)
    {
        ["entity"] = new("SEC"),
        ["id"] = new(s.Id.ToString("D")),
        ["name"] = Text(s.Name),
        ["description"] = Text(s.Description),
        ["hidden"] = new() { BOOL = s.Hidden },
        ["sortOrder"] = new(s.Rank),
    };

    private static MenuSection ToSection(Dictionary<string, AttributeValue> a) => new(
        Guid.Parse(a["id"].S), ReadText(a["name"]), a.TryGetValue("description", out var d) ? ReadText(d) : new Dictionary<string, string>(),
        a.GetValueOrDefault("hidden")?.BOOL ?? false, a["sortOrder"].S);

    private Dictionary<string, AttributeValue> PlacementAttributes(Guid menuId, Placement p)
    {
        var attributes = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("PLC"),
            ["menuId"] = new(menuId.ToString("D")),
            ["sectionId"] = new(p.SectionId.ToString("D")),
            ["itemId"] = new(p.ItemId.ToString("D")),
            ["sortOrder"] = new(p.Rank),
            ["hidden"] = new() { BOOL = p.Hidden },
            ["soldOut"] = new() { BOOL = p.SoldOut },
            [DynamoKeys.Gsi1Pk] = new(ItemPartition(p.ItemId)),
            [DynamoKeys.Gsi1Sk] = new(DynamoKeys.Key("M", menuId.ToString("D"), p.SectionId.ToString("D"))),
        };
        if (p.PriceOverride is { } price)
        {
            attributes["priceOverride"] = new()
            {
                M = new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { ["amount"] = Number(price.Amount), ["currency"] = new(price.Currency) },
            };
        }

        return attributes;
    }

    private static Placement ToPlacement(Dictionary<string, AttributeValue> a) => new(
        Guid.Parse(a["sectionId"].S), Guid.Parse(a["itemId"].S), a["sortOrder"].S,
        a.TryGetValue("priceOverride", out var p) ? new MenuPrice(ReadLong(p.M["amount"]), p.M["currency"].S) : null,
        a.GetValueOrDefault("hidden")?.BOOL ?? false, a.GetValueOrDefault("soldOut")?.BOOL ?? false);

    private static AttributeValue Schedule(MenuSchedule schedule) => new()
    {
        M = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["weekly"] = new()
            {
                L = [.. schedule.Weekly.Select(w => new AttributeValue
                {
                    M = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                    {
                        ["day"] = new(DayName(w.Day)), ["start"] = new(Clock(w.Start)), ["end"] = new(Clock(w.End)),
                    },
                })],
            },
            ["dateOverrides"] = new()
            {
                L = [.. schedule.DateOverrides.Select(o => new AttributeValue
                {
                    M = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                    {
                        ["from"] = new(o.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                        ["to"] = new(o.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                        ["closed"] = new() { BOOL = o.Closed },
                        ["windows"] = new()
                        {
                            L = [.. o.Windows.Select(w => new AttributeValue
                            {
                                M = new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { ["start"] = new(Clock(w.Start)), ["end"] = new(Clock(w.End)) },
                            })],
                        },
                    },
                })],
            },
        },
    };

    private static MenuSchedule ReadSchedule(AttributeValue value) => new(
        [.. (value.M.GetValueOrDefault("weekly")?.L ?? []).Select(w => new WeeklyWindow(
            ParseDay(w.M["day"].S), ParseClock(w.M["start"].S), ParseClock(w.M["end"].S)))],
        [.. (value.M.GetValueOrDefault("dateOverrides")?.L ?? []).Select(o => new DateOverride(
            DateOnly.ParseExact(o.M["from"].S, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateOnly.ParseExact(o.M["to"].S, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            o.M.GetValueOrDefault("closed")?.BOOL ?? false,
            [.. (o.M.GetValueOrDefault("windows")?.L ?? []).Select(w => new TimeWindow(ParseClock(w.M["start"].S), ParseClock(w.M["end"].S)))]))]);

    internal static string DayName(DayOfWeek day) => day.ToString()[..3].ToLowerInvariant();

    internal static DayOfWeek ParseDay(string day) =>
        Enum.GetValues<DayOfWeek>().First(d => DayName(d) == day);

    internal static string Clock(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    internal static TimeOnly ParseClock(string value) => TimeOnly.ParseExact(value, "HH:mm", CultureInfo.InvariantCulture);

    private static AttributeValue Text(IReadOnlyDictionary<string, string> text) =>
        new() { M = text.ToDictionary(t => t.Key, t => new AttributeValue(t.Value), StringComparer.Ordinal) };

    private static Dictionary<string, string> ReadText(AttributeValue value) =>
        (value.M ?? []).ToDictionary(t => t.Key, t => t.Value.S, StringComparer.Ordinal);

    private static AttributeValue Number(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };

    private static long ReadLong(AttributeValue value) => long.Parse(value.N, CultureInfo.InvariantCulture);

    private static AttributeValue Time(DateTimeOffset value) => new(value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));

    private static DateTimeOffset ReadTime(AttributeValue value) =>
        DateTimeOffset.Parse(value.S, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
