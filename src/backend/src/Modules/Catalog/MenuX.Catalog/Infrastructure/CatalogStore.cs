using System.Globalization;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Catalog.Contracts;
using MenuX.Catalog.Domain;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using Microsoft.Extensions.Options;

namespace MenuX.Catalog.Infrastructure;

/// <summary>A catalog change event to write with the change (F3).</summary>
public sealed record CatalogChange(string Type, object Payload);

/// <summary>The cursor doesn't belong to this list (tampered, or from another tenant or status).</summary>
public sealed class InvalidCursorException() : Exception("Invalid cursor.");

/// <summary>
/// Catalog persistence (doc 07 §3.1, patterns C1–C6). Keys always come from <see cref="ITenantContext"/>;
/// reads use the SDK directly, writes go through <see cref="DynamoItemWriter"/> (ADR-09). Admin reads are
/// strongly consistent so an editor sees their own save.
/// </summary>
public sealed class CatalogStore(IAmazonDynamoDB dynamo, DynamoItemWriter writer, IOptions<DynamoOptions> options, ITenantContext tenant)
{
    private const string ItemPrefix = "ITEM";
    private const string GroupPrefix = "MODGRP";

    private string TableName => options.Value.TableName(CatalogTable.Name);

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Catalog access needs a tenant context.");

    private string Root => DynamoKeys.TenantPartition(TenantId);

    // ---------------------------------------------------------------- items

    public async Task<CatalogItem?> GetItemAsync(Guid itemId, CancellationToken ct)
    {
        var item = await GetAsync(ItemKey(itemId), ct).ConfigureAwait(false);
        return item is null ? null : ToItem(item);
    }

    /// <summary>C3: items by status, sorted by F6-normalized name (GSI1), paged with an opaque cursor.</summary>
    public async Task<(IReadOnlyList<CatalogItem> Items, string? Cursor)> ListItemsAsync(string status, int limit, string? cursor, CancellationToken ct)
    {
        var gsi1Pk = StatusPartition(status);
        var start = cursor is null ? null : DecodeCursor(cursor, gsi1Pk);
        var page = await dynamo.QueryAsync(new QueryRequest
        {
            TableName = TableName,
            IndexName = DynamoKeys.Gsi1Index,
            KeyConditionExpression = "#p = :p",
            ExpressionAttributeNames = new Dictionary<string, string> { ["#p"] = DynamoKeys.Gsi1Pk },
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":p"] = new(gsi1Pk) },
            ExclusiveStartKey = start,
            Limit = limit,
        }, ct).ConfigureAwait(false);
        var next = page.LastEvaluatedKey is { Count: > 0 } last ? EncodeCursor(last) : null;
        return ([.. (page.Items ?? []).Select(ToItem)], next);
    }

    /// <summary>
    /// C9 (doc 07, product owner 2026-12-08): items by status whose name in any language contains the
    /// F6-folded search text. Same tenant-scoped GSI1 Query as <see cref="ListItemsAsync"/> (no Scan, no
    /// index, no stored search field); matching happens here. Reads in name order until <paramref name="limit"/>
    /// matches or <paramref name="examineCap"/> examined items, whichever comes first. The cursor is the key
    /// of the last item examined (matching or not) and is bound to the tenant, status and folded text.
    /// </summary>
    public async Task<(IReadOnlyList<CatalogItem> Items, string? Cursor)> SearchItemsAsync(
        string status, string foldedQuery, int limit, int examineCap, string? cursor, CancellationToken ct)
    {
        var gsi1Pk = StatusPartition(status);
        var queryHash = QueryHash(foldedQuery);
        var start = cursor is null ? null : DecodeCursor(cursor, gsi1Pk, queryHash);
        var matches = new List<CatalogItem>(limit);
        var examined = 0;
        Dictionary<string, AttributeValue>? lastExamined = null;
        var exhausted = false;
        while (matches.Count < limit && examined < examineCap)
        {
            var page = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = TableName,
                IndexName = DynamoKeys.Gsi1Index,
                KeyConditionExpression = "#p = :p",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#p"] = DynamoKeys.Gsi1Pk },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":p"] = new(gsi1Pk) },
                ExclusiveStartKey = start,
                Limit = Math.Min(SearchReadPage, examineCap - examined),
            }, ct).ConfigureAwait(false);

            var items = page.Items ?? [];
            var processed = 0;
            foreach (var raw in items)
            {
                examined++;
                processed++;
                lastExamined = CursorKey(raw);
                var item = ToItem(raw);
                if (item.Name.Values.Any(name => NameNormalizer.Fold(name).Contains(foldedQuery, StringComparison.Ordinal)))
                {
                    matches.Add(item);
                }

                if (matches.Count == limit || examined == examineCap)
                {
                    break;
                }
            }

            if (page.LastEvaluatedKey is not { Count: > 0 })
            {
                // DynamoDB says nothing follows this page: finished if every item on it was examined.
                exhausted = processed == items.Count;
                break;
            }

            start = lastExamined ?? page.LastEvaluatedKey;
        }

        var next = exhausted || lastExamined is null ? null : EncodeCursor(lastExamined, queryHash);
        return (matches, next);
    }

    /// <summary>Items read per search Query call (the request-level cap still applies).</summary>
    private const int SearchReadPage = 200;

    /// <summary>The GSI1 key of a returned item (base-table key + index key), as DynamoDB pages from it.</summary>
    private static Dictionary<string, AttributeValue> CursorKey(Dictionary<string, AttributeValue> item) =>
        new(StringComparer.Ordinal)
        {
            [DynamoKeys.Pk] = item[DynamoKeys.Pk],
            [DynamoKeys.Sk] = item[DynamoKeys.Sk],
            [DynamoKeys.Gsi1Pk] = item[DynamoKeys.Gsi1Pk],
            [DynamoKeys.Gsi1Sk] = item[DynamoKeys.Gsi1Sk],
        };

    /// <summary>Binds a search cursor to its text without putting the text in the cursor.</summary>
    private static string QueryHash(string foldedQuery) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(foldedQuery)))[..16];

    /// <summary>Creates the item and its change event in one transaction (F3).</summary>
    public Task CreateItemAsync(CatalogItem item, string defaultLanguage, CatalogChange change, CancellationToken ct) =>
        writer.TransactAsync([writer.Create(CatalogTable.Name, ItemKey(item.Id), ItemAttributes(item, defaultLanguage)), Event(change)], cancellationToken: ct);

    /// <summary>
    /// C4: full replace if the stored version still matches, with the change event in the same transaction
    /// (F3): no event without the write. A stale version throws <see cref="TransactionCanceledException"/>.
    /// </summary>
    public Task ReplaceItemAsync(CatalogItem item, string defaultLanguage, long expectedVersion, CatalogChange change, CancellationToken ct) =>
        writer.TransactAsync(
            [writer.Replace(CatalogTable.Name, ItemKey(item.Id), ItemAttributes(item, defaultLanguage), expectedVersion), Event(change)], cancellationToken: ct);

    // ---------------------------------------------------------------- modifier groups

    public async Task<ModifierGroup?> GetGroupAsync(Guid groupId, CancellationToken ct)
    {
        var item = await GetAsync(GroupKey(groupId), ct).ConfigureAwait(false);
        return item is null ? null : ToGroup(item);
    }

    /// <summary>C6: all modifier groups of the tenant (a small set), sorted by name in the default language.</summary>
    public async Task<IReadOnlyList<ModifierGroup>> ListGroupsAsync(CancellationToken ct)
    {
        var groups = new List<ModifierGroup>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = TableName,
                KeyConditionExpression = "#pk = :pk AND begins_with(#sk, :prefix)",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#pk"] = DynamoKeys.Pk, ["#sk"] = DynamoKeys.Sk },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    [":pk"] = new(Root),
                    [":prefix"] = new(GroupPrefix + "#"),
                },
                ExclusiveStartKey = start,
                ConsistentRead = true,
            }, ct).ConfigureAwait(false);
            groups.AddRange((page.Items ?? []).Select(ToGroup));
            start = page.LastEvaluatedKey is { Count: > 0 } last ? last : null;
        }
        while (start is not null);

        return groups;
    }

    /// <summary>The IDs among <paramref name="groupIds"/> that don't exist in this tenant's catalog (C5).</summary>
    public async Task<IReadOnlyList<Guid>> MissingGroupsAsync(IReadOnlyCollection<Guid> groupIds, CancellationToken ct)
    {
        var found = await BatchGetStatusesAsync(groupIds.Select(GroupKey), ct).ConfigureAwait(false);
        return [.. groupIds.Where(g => !found.ContainsKey(GroupKey(g).Sk))];
    }

    /// <summary>The status of each item that exists in this tenant's catalog (missing IDs are absent).</summary>
    public async Task<IReadOnlyDictionary<Guid, string>> ItemStatusesAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken ct)
    {
        var found = await BatchGetStatusesAsync(itemIds.Select(ItemKey), ct).ConfigureAwait(false);
        return itemIds.Distinct().Where(i => found.ContainsKey(ItemKey(i).Sk)).ToDictionary(i => i, i => found[ItemKey(i).Sk]);
    }

    /// <summary>
    /// Items that exist in this tenant's catalog (any status), strongly consistent; missing IDs are absent.
    /// Throws if keys stay unprocessed, so throttling is never mistaken for a missing item (publish build).
    /// </summary>
    public async Task<IReadOnlyList<CatalogItem>> GetItemsAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken ct) =>
        [.. (await BatchGetAllAsync(itemIds.Distinct().Select(ItemKey), ct).ConfigureAwait(false)).Select(ToItem)];

    /// <summary>Modifier groups that exist in this tenant's catalog (any status), strongly consistent; strict like <see cref="GetItemsAsync"/>.</summary>
    public async Task<IReadOnlyList<ModifierGroup>> GetGroupsAsync(IReadOnlyCollection<Guid> groupIds, CancellationToken ct) =>
        [.. (await BatchGetAllAsync(groupIds.Distinct().Select(GroupKey), ct).ConfigureAwait(false)).Select(ToGroup)];

    private async Task<List<Dictionary<string, AttributeValue>>> BatchGetAllAsync(IEnumerable<DynamoItemKey> keys, CancellationToken ct)
    {
        var found = new List<Dictionary<string, AttributeValue>>();
        foreach (var chunk in keys.Select(ToKeyMap).Chunk(100))
        {
            var pending = new Dictionary<string, KeysAndAttributes> { [TableName] = new() { Keys = [.. chunk], ConsistentRead = true } };
            for (var attempt = 0; pending.Count > 0; attempt++)
            {
                if (attempt == 8)
                {
                    throw new InvalidOperationException("Catalog batch read left keys unprocessed after 8 attempts.");
                }

                if (attempt > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50 * (1 << attempt)), ct).ConfigureAwait(false);
                }

                var response = await dynamo.BatchGetItemAsync(new BatchGetItemRequest { RequestItems = pending }, ct).ConfigureAwait(false);
                found.AddRange(response.Responses?.GetValueOrDefault(TableName) ?? []);
                pending = response.UnprocessedKeys is { Count: > 0 } unprocessed ? unprocessed : [];
            }
        }

        return found;
    }

    /// <summary>Strongly consistent batch read of sort key and status, keyed by sort key.</summary>
    private async Task<Dictionary<string, string>> BatchGetStatusesAsync(IEnumerable<DynamoItemKey> keys, CancellationToken ct)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in keys.Distinct().Select(ToKeyMap).Chunk(100))
        {
            var pending = new Dictionary<string, KeysAndAttributes>
            {
                [TableName] = new()
                {
                    Keys = [.. chunk],
                    ConsistentRead = true,
                    ProjectionExpression = "#sk, #st",
                    ExpressionAttributeNames = new() { ["#sk"] = DynamoKeys.Sk, ["#st"] = "status" },
                },
            };
            for (var attempt = 0; pending.Count > 0 && attempt < 8; attempt++)
            {
                var response = await dynamo.BatchGetItemAsync(new BatchGetItemRequest { RequestItems = pending }, ct).ConfigureAwait(false);
                foreach (var item in response.Responses?.GetValueOrDefault(TableName) ?? [])
                {
                    found[item[DynamoKeys.Sk].S] = item.GetValueOrDefault("status")?.S ?? string.Empty;
                }

                pending = response.UnprocessedKeys is { Count: > 0 } unprocessed ? unprocessed : [];
            }
        }

        return found;
    }

    public Task CreateGroupAsync(ModifierGroup group, CancellationToken ct) =>
        writer.TransactAsync([writer.Create(CatalogTable.Name, GroupKey(group.Id), GroupAttributes(group)), Event(GroupChanged(group))], cancellationToken: ct);

    /// <summary>Versioned replace with its change event (F3); a stale version throws <see cref="TransactionCanceledException"/>.</summary>
    public Task ReplaceGroupAsync(ModifierGroup group, long expectedVersion, CancellationToken ct) =>
        writer.TransactAsync(
            [writer.Replace(CatalogTable.Name, GroupKey(group.Id), GroupAttributes(group), expectedVersion), Event(GroupChanged(group))], cancellationToken: ct);

    /// <summary>Items (any status) of the tenant whose <c>modifierGroupIds</c> contain the group.</summary>
    public async Task<IReadOnlyList<Guid>> ItemsUsingGroupAsync(Guid groupId, CancellationToken ct)
    {
        var found = new List<Guid>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = TableName,
                KeyConditionExpression = "PK = :p AND begins_with(SK, :s)",
                FilterExpression = "contains(modifierGroupIds, :g)",
                ProjectionExpression = "SK",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    [":p"] = new(Root),
                    [":s"] = new(ItemPrefix + "#"),
                    [":g"] = new(groupId.ToString("D")),
                },
                ExclusiveStartKey = start,
                ConsistentRead = true,
            }, ct).ConfigureAwait(false);
            found.AddRange((page.Items ?? []).Select(i => Guid.Parse(i["SK"].S[(ItemPrefix.Length + 1)..])));
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);

        return found;
    }

    // ---------------------------------------------------------------- change events (F3)

    public static CatalogChange ItemChanged(CatalogItem item) => new(CatalogEvents.ItemChanged, new ItemChangedEvent(item.Id, item.Version));

    public static CatalogChange ItemArchived(CatalogItem item) =>
        new(CatalogEvents.ItemArchived, new ItemArchivedEvent(item.Id, item.Version, item.Status == CatalogStatus.Archived));

    private static CatalogChange GroupChanged(ModifierGroup group) => new(CatalogEvents.ModifierGroupChanged, new ModifierGroupChangedEvent(group.Id, group.Version));

    private DynamoWrite Event(CatalogChange change) =>
        DynamoOutbox.Message(writer, CatalogTable.Name, new OutboundMessage(QueueNames.Events, change.Type, TenantId, change.Payload));

    // ---------------------------------------------------------------- keys

    private DynamoItemKey ItemKey(Guid itemId) => new(Root, DynamoKeys.Key(ItemPrefix, itemId.ToString("D")));

    private DynamoItemKey GroupKey(Guid groupId) => new(Root, DynamoKeys.Key(GroupPrefix, groupId.ToString("D")));

    private string StatusPartition(string status) => $"{Root}#{DynamoKeys.Key("ITEMSTATUS", status.ToUpperInvariant())}";

    private static Dictionary<string, AttributeValue> ToKeyMap(DynamoItemKey key) => new(StringComparer.Ordinal)
    {
        [DynamoKeys.Pk] = new(key.Pk),
        [DynamoKeys.Sk] = new(key.Sk),
    };

    private async Task<Dictionary<string, AttributeValue>?> GetAsync(DynamoItemKey key, CancellationToken ct)
    {
        var response = await dynamo.GetItemAsync(new GetItemRequest { TableName = TableName, Key = ToKeyMap(key), ConsistentRead = true }, ct).ConfigureAwait(false);
        return response.Item is { Count: > 0 } item ? item : null;
    }

    // ---------------------------------------------------------------- cursor

    private const string QueryHashField = "q";

    /// <summary>A list cursor (the key), or a search cursor (the key plus the hash of the folded text).</summary>
    private static string EncodeCursor(Dictionary<string, AttributeValue> key, string? queryHash = null)
    {
        var values = key.ToDictionary(k => k.Key, k => k.Value.S, StringComparer.Ordinal);
        if (queryHash is not null)
        {
            values[QueryHashField] = queryHash;
        }

        return Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(values)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Decodes a cursor and checks it belongs to this tenant's list (a cursor only sets a start position).</summary>
    /// <remarks>
    /// A search cursor only works for the same tenant, status and folded search text; a list cursor only
    /// without search text. Anything else is rejected.
    /// </remarks>
    private Dictionary<string, AttributeValue> DecodeCursor(string cursor, string gsi1Pk, string? queryHash = null)
    {
        try
        {
            var base64 = cursor.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(Convert.FromBase64String(base64))
                ?? throw new InvalidCursorException();
            if (values.GetValueOrDefault(QueryHashField) != queryHash)
            {
                throw new InvalidCursorException();
            }

            values.Remove(QueryHashField);
            if (values.Count != 4
                || values.GetValueOrDefault(DynamoKeys.Gsi1Pk) != gsi1Pk
                || values.GetValueOrDefault(DynamoKeys.Pk) != Root
                || values.GetValueOrDefault(DynamoKeys.Sk) is not { } sk || !sk.StartsWith(ItemPrefix + "#", StringComparison.Ordinal)
                || values.GetValueOrDefault(DynamoKeys.Gsi1Sk) is not { Length: > 0 })
            {
                throw new InvalidCursorException();
            }

            return values.ToDictionary(v => v.Key, v => new AttributeValue(v.Value), StringComparer.Ordinal);
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            throw new InvalidCursorException();
        }
    }

    // ---------------------------------------------------------------- mapping

    private Dictionary<string, AttributeValue> ItemAttributes(CatalogItem item, string defaultLanguage)
    {
        var sortName = NameNormalizer.Normalize(item.Name.GetValueOrDefault(defaultLanguage) ?? item.Name.Values.FirstOrDefault() ?? string.Empty);
        var attributes = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("ITEM"),
            ["id"] = new(item.Id.ToString("D")),
            ["name"] = Text(item.Name),
            ["variants"] = new() { L = [.. item.Variants.Select(Variant)] },
            ["modifierGroupIds"] = new() { L = [.. item.ModifierGroupIds.Select(g => new AttributeValue(g.ToString("D")))] },
            ["allergens"] = new() { L = [.. item.Allergens.Select(a => new AttributeValue(a))] },
            ["dietary"] = new() { L = [.. item.Dietary.Select(d => new AttributeValue(d))] },
            ["status"] = new(item.Status),
            [DynamoKeys.Gsi1Pk] = new(StatusPartition(item.Status)),
            [DynamoKeys.Gsi1Sk] = new($"{(sortName.Length == 0 ? "~" : sortName)}#{item.Id:D}"),
        };
        AddAudit(attributes, item.CreatedAt, item.CreatedBy, item.UpdatedAt, item.UpdatedBy);
        if (item.Description.Count > 0)
        {
            attributes["description"] = Text(item.Description);
        }

        if (item.Price is { } price)
        {
            attributes["price"] = Money(price);
        }

        if (item.ContainsPork is { } pork)
        {
            attributes["containsPork"] = new() { BOOL = pork };
        }

        if (item.ContainsAlcohol is { } alcohol)
        {
            attributes["containsAlcohol"] = new() { BOOL = alcohol };
        }

        if (item.HalalStatus is { } halal)
        {
            attributes["halalStatus"] = new(halal);
        }

        if (item.Calories is { } calories)
        {
            attributes["calories"] = Number(calories);
        }

        if (item.ImageAssetId is { } image)
        {
            attributes["imageAssetId"] = new(image.ToString("D"));
        }

        return attributes;
    }

    private static CatalogItem ToItem(Dictionary<string, AttributeValue> a) => new()
    {
        Id = Guid.Parse(a["id"].S),
        Name = ReadText(a["name"]),
        Description = a.TryGetValue("description", out var d) ? ReadText(d) : [],
        Price = a.TryGetValue("price", out var p) ? ReadMoney(p) : null,
        Variants = [.. (a.GetValueOrDefault("variants")?.L ?? []).Select(ReadVariant)],
        ModifierGroupIds = [.. (a.GetValueOrDefault("modifierGroupIds")?.L ?? []).Select(v => Guid.Parse(v.S))],
        Allergens = [.. (a.GetValueOrDefault("allergens")?.L ?? []).Select(v => v.S)],
        Dietary = [.. (a.GetValueOrDefault("dietary")?.L ?? []).Select(v => v.S)],
        ContainsPork = a.TryGetValue("containsPork", out var pork) ? pork.BOOL : null,
        ContainsAlcohol = a.TryGetValue("containsAlcohol", out var alcohol) ? alcohol.BOOL : null,
        HalalStatus = a.GetValueOrDefault("halalStatus")?.S,
        Calories = a.TryGetValue("calories", out var c) ? int.Parse(c.N, CultureInfo.InvariantCulture) : null,
        ImageAssetId = a.TryGetValue("imageAssetId", out var img) ? Guid.Parse(img.S) : null,
        Status = a["status"].S,
        Version = long.Parse(a[DynamoKeys.Version].N, CultureInfo.InvariantCulture),
        CreatedAt = ReadTime(a["createdAt"]),
        CreatedBy = ReadUser(a.GetValueOrDefault("createdBy")),
        UpdatedAt = ReadTime(a["updatedAt"]),
        UpdatedBy = ReadUser(a.GetValueOrDefault("updatedBy")),
    };

    private static Dictionary<string, AttributeValue> GroupAttributes(ModifierGroup group)
    {
        var attributes = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("MODGRP"),
            ["id"] = new(group.Id.ToString("D")),
            ["name"] = Text(group.Name),
            ["options"] = new()
            {
                L = [.. group.Options.Select(o => new AttributeValue
                {
                    M = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                    {
                        ["id"] = new(o.Id.ToString("D")),
                        ["name"] = Text(o.Name),
                        ["priceDelta"] = Money(o.PriceDelta),
                    },
                })],
            },
            ["minSelections"] = Number(group.MinSelections),
            ["maxSelections"] = Number(group.MaxSelections),
            ["status"] = new(group.Status),
        };
        AddAudit(attributes, group.CreatedAt, group.CreatedBy, group.UpdatedAt, group.UpdatedBy);
        return attributes;
    }

    private static ModifierGroup ToGroup(Dictionary<string, AttributeValue> a) => new()
    {
        Id = Guid.Parse(a["id"].S),
        Name = ReadText(a["name"]),
        Options = [.. (a.GetValueOrDefault("options")?.L ?? []).Select(o => new ModifierOption(
            Guid.Parse(o.M["id"].S), ReadText(o.M["name"]), ReadMoney(o.M["priceDelta"])))],
        MinSelections = int.Parse(a["minSelections"].N, CultureInfo.InvariantCulture),
        MaxSelections = int.Parse(a["maxSelections"].N, CultureInfo.InvariantCulture),
        Status = a["status"].S,
        Version = long.Parse(a[DynamoKeys.Version].N, CultureInfo.InvariantCulture),
        CreatedAt = ReadTime(a["createdAt"]),
        CreatedBy = ReadUser(a.GetValueOrDefault("createdBy")),
        UpdatedAt = ReadTime(a["updatedAt"]),
        UpdatedBy = ReadUser(a.GetValueOrDefault("updatedBy")),
    };

    private static void AddAudit(Dictionary<string, AttributeValue> attributes, DateTimeOffset createdAt, Guid? createdBy, DateTimeOffset updatedAt, Guid? updatedBy)
    {
        attributes["createdAt"] = new(createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        attributes["updatedAt"] = new(updatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        if (createdBy is { } c)
        {
            attributes["createdBy"] = new(c.ToString("D"));
        }

        if (updatedBy is { } u)
        {
            attributes["updatedBy"] = new(u.ToString("D"));
        }
    }

    private static AttributeValue Variant(ItemVariant v)
    {
        var map = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["id"] = new(v.Id.ToString("D")),
            ["name"] = Text(v.Name),
            ["price"] = Money(v.Price),
        };
        if (v.Calories is { } calories)
        {
            map["calories"] = Number(calories);
        }

        return new AttributeValue { M = map };
    }

    private static ItemVariant ReadVariant(AttributeValue v) => new(
        Guid.Parse(v.M["id"].S), ReadText(v.M["name"]), ReadMoney(v.M["price"]),
        v.M.TryGetValue("calories", out var c) ? int.Parse(c.N, CultureInfo.InvariantCulture) : null);

    private static AttributeValue Text(LocalizedText text) =>
        new() { M = text.ToDictionary(t => t.Key, t => new AttributeValue(t.Value), StringComparer.Ordinal) };

    private static LocalizedText ReadText(AttributeValue value) =>
        new((value.M ?? []).ToDictionary(t => t.Key, t => t.Value.S, StringComparer.Ordinal));

    private static AttributeValue Money(Price price) => new()
    {
        M = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["amount"] = Number(price.Amount),
            ["currency"] = new(price.Currency),
        },
    };

    private static Price ReadMoney(AttributeValue value) =>
        new(long.Parse(value.M["amount"].N, CultureInfo.InvariantCulture), value.M["currency"].S);

    private static AttributeValue Number(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };

    private static DateTimeOffset ReadTime(AttributeValue value) =>
        DateTimeOffset.Parse(value.S, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static Guid? ReadUser(AttributeValue? value) => value?.S is { } s ? Guid.Parse(s) : null;
}
