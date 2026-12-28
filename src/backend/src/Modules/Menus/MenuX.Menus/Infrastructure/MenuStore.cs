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
public sealed class MenuStore(
    IAmazonDynamoDB dynamo, DynamoItemWriter writer, IOptions<DynamoOptions> options, ITenantContext tenant,
    IOptions<MenuReadOptions> readOptions, IMenuPublishReadObserver readObserver)
{
    /// <summary>
    /// Header attributes that are never written from a header the application read (D5-2, D5-15, D5-16):
    /// the catalog and publication handlers change them without touching <c>META</c>, so the M3 version
    /// check can't see their writes, and a SET from a stale copy would silently undo them. Only
    /// <c>ADD changeSeq 1</c> and the conditional publication-event updates change them. A handler-owned
    /// field added later (e.g. <c>lastPublishedInfo</c>) belongs here too.
    /// </summary>
    public static readonly IReadOnlySet<string> CounterAttributes =
        new HashSet<string>(StringComparer.Ordinal) { ChangeSeqAttribute, PublishedChangeSeqAttribute, PublicationRevisionAttribute };

    internal const string ChangeSeqAttribute = "changeSeq";
    internal const string PublishedChangeSeqAttribute = "publishedChangeSeq";
    internal const string PublicationRevisionAttribute = "publicationRevision";
    private const string FlagAttribute = "hasUnpublishedChanges";

    /// <summary>Attempts of <see cref="ReadPublishSourceAsync"/> before it reports <see cref="PublishReadOutcome.Unstable"/> (D5-16).</summary>
    public const int PublishReadAttempts = 3;

    private const string MenuPrefix = "MENU";
    private const string MetaSk = "META";
    private const string SectionPrefix = "SEC";
    private const string PlacementPrefix = "PLC";

    private string TableName => options.Value.TableName(MenusTable.Name);

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Menu access needs a tenant context.");

    private string Root => DynamoKeys.TenantPartition(TenantId);

    // ---------------------------------------------------------------- header counters and the flag (F3, D5-2, D5-15)

    /// <summary>
    /// A catalog change touched this menu (F3, D5-2): <c>SET hasUnpublishedChanges = true ADD changeSeq 1</c>
    /// on an existing header; false if the menu doesn't exist (never creates one). Doesn't touch <c>META</c>
    /// or <c>draftVersion</c>, so it never causes an editor version conflict. Not idempotent: a duplicate
    /// event adds 1 again, which only makes a later clear fail (the safe side).
    /// </summary>
    public async Task<bool> MarkCatalogChangedAsync(Guid menuId, CancellationToken ct)
    {
        try
        {
            await writer.ExecuteAsync(writer.Update(MenusTable.Name, HeaderKey(menuId), new DynamoUpdate()
                .Set(FlagAttribute, new AttributeValue { BOOL = true })
                .Add(ChangeSeqAttribute, Number(1))), ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// As <see cref="MarkCatalogChangedAsync"/>, for a menu the index missed (D5-20): only while <c>changeSeq</c> is
    /// still <paramref name="expectedChangeSeq"/> (missing = 0), so repeating it changes nothing. False if the
    /// counter moved or the menu doesn't exist.
    /// </summary>
    public async Task<bool> MarkMissedCatalogChangeAsync(Guid menuId, long expectedChangeSeq, CancellationToken ct)
    {
        var condition = new DynamoCondition(
            expectedChangeSeq == 0 ? "(attribute_not_exists(#seq) OR #seq = :seq)" : "#seq = :seq",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["#seq"] = ChangeSeqAttribute },
            new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":seq"] = Number(expectedChangeSeq) });
        try
        {
            await writer.ExecuteAsync(writer.Update(MenusTable.Name, HeaderKey(menuId), new DynamoUpdate()
                .Set(FlagAttribute, new AttributeValue { BOOL = true })
                .Add(ChangeSeqAttribute, Number(1)), condition: condition), ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The only way to clear the flag (D5-2, D5-10, D5-15): after a PUBLISH commit or an UNCHANGED outcome
    /// whose snapshot started at <paramref name="sourceChangeSeq"/> and whose live revision is
    /// <paramref name="pointerRevision"/>. Clears only if no source change happened since
    /// (<c>changeSeq = :s</c>, missing = 0) and no newer publication was applied
    /// (<c>publicationRevision ≤ :rev</c>, missing = 0). False when the condition fails (the expected
    /// outcome after a concurrent change) or the menu doesn't exist.
    /// </summary>
    public async Task<bool> ClearUnpublishedAsync(Guid menuId, long sourceChangeSeq, long pointerRevision, CancellationToken ct)
    {
        var values = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            [":seq"] = Number(sourceChangeSeq),
            [":rev"] = Number(pointerRevision),
        };
        var names = new Dictionary<string, string>(StringComparer.Ordinal) { ["#seq"] = ChangeSeqAttribute, ["#rev"] = PublicationRevisionAttribute };
        var sequence = sourceChangeSeq == 0 ? "(attribute_not_exists(#seq) OR #seq = :seq)" : "#seq = :seq";
        var condition = new DynamoCondition($"{sequence} AND (attribute_not_exists(#rev) OR #rev <= :rev)", names, values);
        try
        {
            await writer.ExecuteAsync(writer.Update(MenusTable.Name, HeaderKey(menuId), new DynamoUpdate()
                .Set(FlagAttribute, new AttributeValue { BOOL = false })
                .Set(PublishedChangeSeqAttribute, Number(sourceChangeSeq))
                .Set(PublicationRevisionAttribute, Number(pointerRevision)), condition: condition), ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// A ROLLBACK or UNPUBLISH changed what is live (D5-15): <c>SET hasUnpublishedChanges = true,
    /// publicationRevision = :rev</c>, only if <paramref name="pointerRevision"/> is newer than any publication
    /// applied so far. Never clears the flag and never changes <c>changeSeq</c> or <c>publishedChangeSeq</c>.
    /// False if an equal or newer publication was already applied (duplicate, late event) or the menu doesn't exist.
    /// </summary>
    public async Task<bool> MarkPublicationChangedAsync(Guid menuId, long pointerRevision, CancellationToken ct)
    {
        var condition = new DynamoCondition(
            "attribute_not_exists(#rev) OR #rev < :rev",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["#rev"] = PublicationRevisionAttribute },
            new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":rev"] = Number(pointerRevision) });
        try
        {
            await writer.ExecuteAsync(writer.Update(MenusTable.Name, HeaderKey(menuId), new DynamoUpdate()
                .Set(FlagAttribute, new AttributeValue { BOOL = true })
                .Set(PublicationRevisionAttribute, Number(pointerRevision)), condition: condition), ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reactivation (D6-12): <c>SET hasUnpublishedChanges = true</c> on an existing header and nothing else — not
    /// <c>draftVersion</c>, <c>changeSeq</c>, <c>publishedChangeSeq</c> or <c>publicationRevision</c>, so no editor
    /// conflict, and the D5-15 rules stay as they are. Idempotent. False if the menu doesn't exist (never creates one).
    /// </summary>
    public async Task<bool> MarkReactivatedAsync(Guid menuId, CancellationToken ct)
    {
        try
        {
            await writer.ExecuteAsync(writer.Update(MenusTable.Name, HeaderKey(menuId), new DynamoUpdate()
                .Set(FlagAttribute, new AttributeValue { BOOL = true })), ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>The newest tenant <c>status_version</c> whose reactivation marked every menu (D6-12), or null.</summary>
    public async Task<long?> GetReactivationHandledAsync(CancellationToken ct)
    {
        var response = await dynamo.GetItemAsync(new GetItemRequest { TableName = TableName, Key = ToKeyMap(ReactivationKey), ConsistentRead = true }, ct)
            .ConfigureAwait(false);
        return response.Item is { Count: > 0 } item ? ReadLong(item[HandledAttribute]) : null;
    }

    /// <summary>
    /// Records that every menu was marked for <paramref name="statusVersion"/>, after the marking (D6-12): the record only
    /// grows. Created on first use without an upsert (<c>attribute_not_exists</c>), then updated while older.
    /// </summary>
    public async Task RecordReactivationHandledAsync(long statusVersion, DateTimeOffset now, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var handled = await GetReactivationHandledAsync(ct).ConfigureAwait(false);
            if (handled >= statusVersion)
            {
                return;
            }

            try
            {
                await writer.ExecuteAsync(handled is null
                    ? writer.Create(MenusTable.Name, ReactivationKey, new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                    {
                        ["entity"] = new("REACTIVATION"),
                        [HandledAttribute] = Number(statusVersion),
                        ["updatedAt"] = Time(now),
                    })
                    : writer.Update(MenusTable.Name, ReactivationKey, new DynamoUpdate()
                        .Set(HandledAttribute, Number(statusVersion))
                        .Set("updatedAt", Time(now)), condition: new DynamoCondition(
                            "#h < :v",
                            new Dictionary<string, string>(StringComparer.Ordinal) { ["#h"] = HandledAttribute },
                            new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":v"] = Number(statusVersion) })), ct).ConfigureAwait(false);
                return;
            }
            catch (ConditionalCheckFailedException) when (attempt < 3)
            {
                // Another handler or the reconciler wrote it first: read again.
            }
        }
    }

    // ---------------------------------------------------------------- reads

    /// <summary>
    /// M6: the menus that place any of <paramref name="itemIds"/> (GSI1 on placements, eventually
    /// consistent: a placement written a moment ago may be missing; the coverage check finds it, D5-20).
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

    /// <summary>True if the menu places any of <paramref name="itemIds"/> now (its own partition, strongly consistent; no index).</summary>
    public async Task<bool> PlacesAnyAsync(Guid menuId, IReadOnlySet<Guid> itemIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var placements = await QueryAllAsync(MenuPartition(menuId), PlacementPrefix + "#", ct).ConfigureAwait(false);
        return placements.Any(p => itemIds.Contains(Guid.Parse(p["itemId"].S)));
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
        return ToDraft(header, items);
    }

    /// <summary>Builds the draft from the header and the menu partition's items; <c>Version</c> is the partition's <c>META.version</c> (0 if absent).</summary>
    private static MenuDraft ToDraft(MenuHeader header, IReadOnlyList<Dictionary<string, AttributeValue>> items)
    {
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

    /// <summary>
    /// The draft as one consistent state for publishing (D5-2, D5-16; doc 04 §4.1): <c>META</c> (v1) →
    /// header (<c>sourceChangeSeq</c>) → every page of the menu partition (its <c>META</c> item must equal v1) →
    /// <c>META</c> (v2), all strongly consistent. Every draft edit increments <c>META</c> in its transaction and
    /// a single <c>GetItem</c> is serializable with transactions, so any edit committed after v1 — between
    /// query pages, too — makes v2 &gt; v1. v1 = v2 proves one draft state; otherwise it retries, then reports
    /// <see cref="PublishReadOutcome.Unstable"/>, never a mixed result.
    /// </summary>
    public async Task<PublishRead> ReadPublishSourceAsync(Guid menuId, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= PublishReadAttempts; attempt++)
        {
            var v1 = await ReadMetaVersionAsync(menuId, ct).ConfigureAwait(false);
            if (v1 is null)
            {
                return new PublishRead(PublishReadOutcome.NotFound, null, attempt);
            }

            await readObserver.OnStepAsync(new PublishReadStep(menuId, attempt, PublishReadStepKind.AfterFirstMeta, 0), ct).ConfigureAwait(false);
            var header = await GetHeaderAsync(menuId, ct).ConfigureAwait(false);
            if (header is null)
            {
                return new PublishRead(PublishReadOutcome.NotFound, null, attempt);
            }

            await readObserver.OnStepAsync(new PublishReadStep(menuId, attempt, PublishReadStepKind.AfterHeader, 0), ct).ConfigureAwait(false);
            var items = await QueryAllAsync(MenuPartition(menuId), null, ct, menuId, attempt).ConfigureAwait(false);
            await readObserver.OnStepAsync(new PublishReadStep(menuId, attempt, PublishReadStepKind.BeforeSecondMeta, 0), ct).ConfigureAwait(false);
            var v2 = await ReadMetaVersionAsync(menuId, ct).ConfigureAwait(false);

            var draft = ToDraft(header, items);
            if (v2 == v1 && draft.Version == v1)
            {
                return new PublishRead(PublishReadOutcome.Found, draft, attempt);
            }
        }

        return new PublishRead(PublishReadOutcome.Unstable, null, PublishReadAttempts);
    }

    /// <summary>
    /// <c>META</c> (v1) → header → <c>META</c> (v2), strongly consistent: v1 = v2 proves the header belongs to
    /// draft version v1 (every draft edit bumps <c>META</c> in its transaction). Retried; then Unstable.
    /// </summary>
    public async Task<(PublishReadOutcome Outcome, long Version, MenuHeader? Header)> ReadPublishHeaderAsync(Guid menuId, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= PublishReadAttempts; attempt++)
        {
            var v1 = await ReadMetaVersionAsync(menuId, ct).ConfigureAwait(false);
            var header = v1 is null ? null : await GetHeaderAsync(menuId, ct).ConfigureAwait(false);
            if (v1 is null || header is null)
            {
                return (PublishReadOutcome.NotFound, 0, null);
            }

            if (await ReadMetaVersionAsync(menuId, ct).ConfigureAwait(false) == v1)
            {
                return (PublishReadOutcome.Found, v1.Value, header);
            }
        }

        return (PublishReadOutcome.Unstable, 0, null);
    }

    private async Task<long?> ReadMetaVersionAsync(Guid menuId, CancellationToken ct)
    {
        var response = await dynamo.GetItemAsync(new GetItemRequest { TableName = TableName, Key = ToKeyMap(MetaKey(menuId)), ConsistentRead = true }, ct)
            .ConfigureAwait(false);
        return response.Item is { Count: > 0 } item ? ReadLong(item[DynamoKeys.Version]) : null;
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

    /// <summary>
    /// The header after a draft change: content, <c>draftVersion</c> mirror, <c>hasUnpublishedChanges = true</c>
    /// and <c>ADD changeSeq 1</c> (D5-2). The counters (<see cref="CounterAttributes"/>) are never SET from
    /// <paramref name="header"/>, which is the copy read before the change, and the flag is always set to true
    /// here: only <see cref="ClearUnpublishedAsync"/> may set it to false.
    /// </summary>
    public DynamoWrite UpdateHeader(MenuHeader header)
    {
        var update = new DynamoUpdate();
        foreach (var (name, value) in HeaderAttributes(header)
            .Where(a => a.Key is not ("entity" or "id" or "createdAt" or "createdBy" or FlagAttribute) && !CounterAttributes.Contains(a.Key)))
        {
            update.Set(name, value);
        }

        update.Set(FlagAttribute, new AttributeValue { BOOL = true });
        update.Add(ChangeSeqAttribute, Number(1));

        if (header.Schedule is null)
        {
            update.Remove("schedule");
        }

        if (header.Design is null)
        {
            update.Remove("design");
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

    private const string HandledAttribute = "handledStatusVersion";

    private DynamoItemKey ReactivationKey => new(Root, "REACTIVATION");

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

    /// <summary>
    /// All items of a partition, page by page (strongly consistent). With <paramref name="observedMenu"/>, the
    /// read observer is called after every page except the last (test hook, D5-16).
    /// </summary>
    private async Task<List<Dictionary<string, AttributeValue>>> QueryAllAsync(
        string pk, string? skPrefix, CancellationToken ct, Guid? observedMenu = null, int attempt = 0)
    {
        var items = new List<Dictionary<string, AttributeValue>>();
        Dictionary<string, AttributeValue>? start = null;
        var pageNumber = 0;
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
                Limit = readOptions.Value.QueryPageSize,
            }, ct).ConfigureAwait(false);
            items.AddRange(page.Items ?? []);
            start = page.LastEvaluatedKey is { Count: > 0 } last ? last : null;
            pageNumber++;
            if (observedMenu is Guid menuId && start is not null)
            {
                await readObserver.OnStepAsync(new PublishReadStep(menuId, attempt, PublishReadStepKind.AfterPage, pageNumber), ct).ConfigureAwait(false);
            }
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
            [FlagAttribute] = new() { BOOL = h.HasUnpublishedChanges },
            ["draftVersion"] = Number(h.DraftVersion),
            [ChangeSeqAttribute] = Number(h.ChangeSeq),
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

        if (h.Design is { } design)
        {
            attributes["design"] = new()
            {
                M = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    ["template"] = new(design.Template),
                    ["version"] = Number(design.Version),
                    ["options"] = Text(design.Options),
                },
            };
            if (design.Typography is { } fonts)
            {
                attributes["design"].M["typography"] = new()
                {
                    M = new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { ["key"] = new(fonts.Key), ["version"] = Number(fonts.Version) },
                };
            }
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
        Design = a.TryGetValue("design", out var ds) ? ReadDesign(ds.M) : null,
        HasUnpublishedChanges = a.GetValueOrDefault(FlagAttribute)?.BOOL ?? false,
        DraftVersion = a.TryGetValue("draftVersion", out var v) ? ReadLong(v) : 1,
        ChangeSeq = a.TryGetValue(ChangeSeqAttribute, out var cs) ? ReadLong(cs) : 0,
        PublishedChangeSeq = a.TryGetValue(PublishedChangeSeqAttribute, out var ps) ? ReadLong(ps) : 0,
        PublicationRevision = a.TryGetValue(PublicationRevisionAttribute, out var pr) ? ReadLong(pr) : 0,
        CreatedAt = ReadTime(a["createdAt"]),
        CreatedBy = a.GetValueOrDefault("createdBy")?.S is { } cb ? Guid.Parse(cb) : null,
        UpdatedAt = ReadTime(a["updatedAt"]),
        UpdatedBy = a.GetValueOrDefault("updatedBy")?.S is { } ub ? Guid.Parse(ub) : null,
    };

    private static MenuDesign ReadDesign(Dictionary<string, AttributeValue> a) =>
        new(a["template"].S, (int)ReadLong(a["version"]), ReadText(a["options"]))
        {
            Typography = a.TryGetValue("typography", out var t) ? new MenuTypography(t.M["key"].S, (int)ReadLong(t.M["version"])) : null,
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
