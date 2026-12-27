using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Export;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MenuX.Infrastructure.Dynamo;

/// <summary>
/// The kinds of items (attribute <c>entity</c>) in a module table: <see cref="Sections"/> go into the export under the
/// given name, <see cref="Internal"/> are MenuX's own records (locks, jobs, retry keys) and are left out. A kind in
/// neither list is exported under <c>other</c>, so new data can't be forgotten silently, and a test fails until it is listed.
/// </summary>
public sealed record DynamoExportMap(IReadOnlyDictionary<string, string> Sections, IReadOnlyCollection<string> Internal)
{
    public const string Other = "other";

    /// <summary>The module's own bookkeeping attributes, left out of the exported items.</summary>
    public IReadOnlyCollection<string> HiddenAttributes { get; init; } = [];

    /// <summary>Adds an attribute that an item keeps only in its key (e.g. the code of a QR code).</summary>
    public Action<Dictionary<string, AttributeValue>>? AddFromKey { get; init; }

    /// <summary>For items in a menu's own partition (<c>…#M#{menuId}</c>) that don't repeat the menu's ID.</summary>
    public static void AddMenuId(Dictionary<string, AttributeValue> item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var partition = item[DynamoKeys.Pk].S;
        var start = partition.LastIndexOf("#M#", StringComparison.Ordinal);
        if (start >= 0)
        {
            item.TryAdd("menuId", new AttributeValue(partition[(start + 3)..]));
        }
    }

    /// <summary>The section of a kind, or null if it is internal.</summary>
    public string? SectionOf(string entity) =>
        Sections.TryGetValue(entity, out var section) ? section : Internal.Contains(entity) ? null : Other;
}

/// <summary>
/// Export of one module table (doc 07 §7.4): finds the tenant's items through <c>TenantIndex</c>, exactly like
/// <see cref="DynamoTenantPurge"/>, reads them and writes <c>{module}.json</c> with one list per kind.
/// </summary>
public sealed class DynamoTenantExport(string moduleKey, string table, DynamoExportMap map, IServiceScopeFactory scopes) : ITenantDataExport
{
    private const int BatchSize = 100; // BatchGetItem limit

    // Keys and bookkeeping of the storage, without meaning for the business.
    private static readonly HashSet<string> TechnicalAttributes = new(StringComparer.Ordinal)
    {
        DynamoKeys.Pk, DynamoKeys.Sk, DynamoKeys.TenantPk, DynamoKeys.TenantSk, DynamoKeys.Gsi1Pk, DynamoKeys.Gsi1Sk,
        DynamoKeys.Gsi2Pk, DynamoKeys.Gsi2Sk,
        "version", "ttl",
    };

    public string ModuleKey => moduleKey;

    public async Task ExportAsync(Guid tenantId, TenantExportArchive archive, CancellationToken cancellationToken) =>
        await WriteTableAsync(scopes, moduleKey, table, map, tenantId, archive, cancellationToken).ConfigureAwait(false);

    /// <summary>Writes the table's file and returns the exported items; modules that also store files (S3) compose this.</summary>
    public static async Task<IReadOnlyList<Dictionary<string, AttributeValue>>> WriteTableAsync(
        IServiceScopeFactory scopes, string moduleKey, string table, DynamoExportMap map, Guid tenantId, TenantExportArchive archive, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(archive);
        var items = await ReadAsync(scopes, table, tenantId, cancellationToken).ConfigureAwait(false);
        items.ForEach(i => map.AddFromKey?.Invoke(i));
        var exported = items.Select(i => (Section: map.SectionOf(Entity(i)), Item: i)).Where(i => i.Section is not null).ToList();
        await archive.AddJsonAsync($"{moduleKey}.json", json =>
        {
            json.WriteStartObject();
            foreach (var section in map.Sections.Values.Append(DynamoExportMap.Other).Distinct(StringComparer.Ordinal))
            {
                var ofSection = exported.Where(i => i.Section == section).ToList();
                if (section == DynamoExportMap.Other && ofSection.Count == 0)
                {
                    continue;
                }

                json.WriteStartArray(section);
                foreach (var (_, item) in ofSection)
                {
                    json.WriteStartObject();
                    foreach (var (name, value) in item.OrderBy(a => a.Key, StringComparer.Ordinal))
                    {
                        if (!TechnicalAttributes.Contains(name) && !map.HiddenAttributes.Contains(name) && (name != "entity" || section == DynamoExportMap.Other))
                        {
                            json.WritePropertyName(name);
                            Write(json, value);
                        }
                    }

                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }

            json.WriteEndObject();
        }, cancellationToken).ConfigureAwait(false);
        return [.. exported.Select(i => i.Item)];
    }

    public static string Entity(Dictionary<string, AttributeValue> item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.TryGetValue("entity", out var entity) ? entity.S : string.Empty;
    }

    private static async Task<List<Dictionary<string, AttributeValue>>> ReadAsync(
        IServiceScopeFactory scopes, string table, Guid tenantId, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;
            var dynamo = services.GetRequiredService<IAmazonDynamoDB>();
            var tableName = services.GetRequiredService<IOptions<DynamoOptions>>().Value.TableName(services.GetRequiredService<DynamoTableRegistry>().Get(table).Name);
            var items = new List<Dictionary<string, AttributeValue>>();
            Dictionary<string, AttributeValue>? start = null;
            do
            {
                var page = await dynamo.QueryAsync(new QueryRequest
                {
                    TableName = tableName,
                    IndexName = DynamoKeys.TenantIndex,
                    KeyConditionExpression = "#t = :t",
                    ExpressionAttributeNames = new() { ["#t"] = DynamoKeys.TenantPk },
                    ExpressionAttributeValues = new() { [":t"] = new(DynamoKeys.TenantPartition(tenantId)) },
                    ExclusiveStartKey = start,
                }, cancellationToken).ConfigureAwait(false);

                // Sent and waiting messages are the largest group and never exported: not even read.
                var keys = (page.Items ?? [])
                    .Where(i => !i[DynamoKeys.Pk].S.EndsWith("#OUTBOX", StringComparison.Ordinal))
                    .Select(i => new Dictionary<string, AttributeValue> { [DynamoKeys.Pk] = i[DynamoKeys.Pk], [DynamoKeys.Sk] = i[DynamoKeys.Sk] });
                foreach (var batch in keys.Chunk(BatchSize))
                {
                    items.AddRange(await GetAsync(dynamo, tableName, [.. batch], cancellationToken).ConfigureAwait(false));
                }

                start = page.LastEvaluatedKey is { Count: > 0 } last ? last : null;
            }
            while (start is not null);

            // Defence in depth: the index partition already contains only this tenant.
            var partition = DynamoKeys.TenantPartition(tenantId);
            return items.TrueForAll(i => i[DynamoKeys.TenantPk].S == partition)
                ? [.. items.OrderBy(i => i[DynamoKeys.Pk].S, StringComparer.Ordinal).ThenBy(i => i[DynamoKeys.Sk].S, StringComparer.Ordinal)]
                : throw new InvalidOperationException($"Export of {table} read an item of another tenant.");
        }
    }

    private static async Task<List<Dictionary<string, AttributeValue>>> GetAsync(
        IAmazonDynamoDB dynamo, string tableName, List<Dictionary<string, AttributeValue>> keys, CancellationToken cancellationToken)
    {
        var items = new List<Dictionary<string, AttributeValue>>();
        for (var attempt = 0; keys.Count > 0; attempt++)
        {
            if (attempt > 0)
            {
                // DynamoDB returns the rest as unprocessed when it is busy or the answer is over 16 MB.
                if (attempt > 8)
                {
                    throw new InvalidOperationException($"Export of {tableName}: {keys.Count} item(s) not returned after {attempt} attempts.");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50 * Math.Pow(2, attempt)), cancellationToken).ConfigureAwait(false);
            }

            var response = await dynamo.BatchGetItemAsync(new BatchGetItemRequest
            {
                RequestItems = new() { [tableName] = new KeysAndAttributes { Keys = keys, ConsistentRead = true } },
            }, cancellationToken).ConfigureAwait(false);
            items.AddRange(response.Responses?.GetValueOrDefault(tableName) ?? []);
            keys = response.UnprocessedKeys?.GetValueOrDefault(tableName)?.Keys ?? [];
        }

        return items;
    }

    private static void Write(Utf8JsonWriter json, AttributeValue value)
    {
        if (value.S is not null)
        {
            json.WriteStringValue(value.S);
        }
        else if (value.N is not null)
        {
            json.WriteRawValue(value.N); // exact: never through floating point
        }
        else if (value.BOOL is { } flag)
        {
            json.WriteBooleanValue(flag);
        }
        else if (value.M is not null)
        {
            json.WriteStartObject();
            foreach (var (name, child) in value.M)
            {
                json.WritePropertyName(name);
                Write(json, child);
            }

            json.WriteEndObject();
        }
        else if (value.L is not null)
        {
            json.WriteStartArray();
            value.L.ForEach(child => Write(json, child));
            json.WriteEndArray();
        }
        else if (value.SS is not null)
        {
            json.WriteStartArray();
            value.SS.ForEach(json.WriteStringValue);
            json.WriteEndArray();
        }
        else
        {
            json.WriteNullValue();
        }
    }
}
