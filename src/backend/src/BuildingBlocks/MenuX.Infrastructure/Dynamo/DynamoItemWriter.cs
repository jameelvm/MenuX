using System.Text;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Tenancy;
using Microsoft.Extensions.Options;

namespace MenuX.Infrastructure.Dynamo;

/// <summary>
/// The only intentional upserts (F5, approved 2026-12-02). Every other write either creates a new item
/// (<c>attribute_not_exists</c>) or changes an existing one (<c>attribute_exists</c>).
/// </summary>
public enum IntentionalUpsert
{
    /// <summary>Per-location <c>MANIFEST</c> state item (Publishing, created on first publish).</summary>
    Manifest,

    /// <summary>Counters created on first increment.</summary>
    Counter,

    /// <summary>
    /// Publish idempotency key (Publishing, D5-11): put with <c>attribute_not_exists(PK) OR expiresAt &lt; :now</c>,
    /// so an expired key is replaced without depending on TTL deletion.
    /// </summary>
    IdempotencyKey,
}

/// <summary>
/// An extra condition from the caller. Its placeholders must not start with <c>#w</c> or <c>:w</c>
/// (reserved for the writer).
/// </summary>
public sealed record DynamoCondition(
    string Expression,
    IReadOnlyDictionary<string, string>? Names = null,
    IReadOnlyDictionary<string, AttributeValue>? Values = null);

/// <summary>The attribute changes of an update. Attribute names are plain names; the writer adds placeholders.</summary>
public sealed class DynamoUpdate
{
    internal List<KeyValuePair<string, AttributeValue>> Sets { get; } = [];

    internal List<KeyValuePair<string, AttributeValue>> Adds { get; } = [];

    internal List<string> Removes { get; } = [];

    public DynamoUpdate Set(string attribute, AttributeValue value)
    {
        Sets.Add(new(attribute, value));
        return this;
    }

    /// <summary>Numeric increment or set union (<c>ADD</c>).</summary>
    public DynamoUpdate Add(string attribute, AttributeValue value)
    {
        Adds.Add(new(attribute, value));
        return this;
    }

    public DynamoUpdate Remove(string attribute)
    {
        Removes.Add(attribute);
        return this;
    }

    internal IEnumerable<string> Attributes => Sets.Select(s => s.Key).Concat(Adds.Select(a => a.Key)).Concat(Removes);
}

/// <summary>A prepared write: run alone with <see cref="DynamoItemWriter.ExecuteAsync"/> or as part of a transaction.</summary>
public sealed class DynamoWrite
{
    internal DynamoWrite(TransactWriteItem item) => Item = item;

    internal TransactWriteItem Item { get; }
}

/// <summary>A batch purge couldn't finish within the retry budget (TI-9); the module row is marked failed and retried.</summary>
public sealed class DynamoBatchIncompleteException(string message) : Exception(message)
{
    public DynamoBatchIncompleteException()
        : this("The batch write did not complete.")
    {
    }

    public DynamoBatchIncompleteException(string message, Exception innerException)
        : this(message + " " + innerException?.Message)
    {
    }
}

/// <summary>
/// The single DynamoDB write path (ADR-09, accepted 2026-12-02; doc 07 §1 principles 9–12; TI-1, TI-2,
/// TI-7, F5). Every Put/Update/Delete — alone, in a transaction or in a batch — is built here:
/// <list type="bullet">
/// <item>the tenant comes from <see cref="ITenantContext"/>, never from callers, and the partition key must
/// belong to it (<c>T#{tenantId}</c> or <c>T#{tenantId}#…</c>, or a registered global prefix);</item>
/// <item><c>TENANT_PK</c>/<c>TENANT_SK</c> are always set (Put) or kept with <c>if_not_exists</c> (Update);</item>
/// <item>no accidental upserts: creates require <c>attribute_not_exists</c>, changes <c>attribute_exists</c>,
/// except the explicit <see cref="IntentionalUpsert"/> cases;</item>
/// <item>keys follow the character rules and callers can't set or remove <c>PK</c>, <c>SK</c>, <c>TENANT_*</c>.</item>
/// </list>
/// Batch writes are deletes only (purge): <c>BatchWriteItem</c> puts can't carry conditions.
/// An architecture test forbids SDK write calls anywhere else.
/// </summary>
public sealed class DynamoItemWriter(IAmazonDynamoDB dynamo, DynamoTableRegistry tables, IOptions<DynamoOptions> options, ITenantContext tenantContext)
{
    public const int MaxTransactionItems = 100;
    public const int BatchSize = 25;
    public const int MaxBatchAttempts = 8;

    private const string PkName = "#w_pk";
    private const string TenantPkName = "#w_tpk";
    private const string TenantSkName = "#w_tsk";
    private const string VersionName = "#w_ver";
    private const string CreateCondition = $"attribute_not_exists({PkName})";

    private static readonly HashSet<string> ThrottlingCodes = new(StringComparer.Ordinal)
    {
        "ProvisionedThroughputExceededException", "RequestLimitExceeded", "ThrottlingException",
    };

    /// <summary>Creates a new item (fails if it exists) with <c>version = 1</c>.</summary>
    public DynamoWrite Create(string table, DynamoItemKey key, IReadOnlyDictionary<string, AttributeValue> attributes, DynamoCondition? condition = null) =>
        Put(table, key, attributes, version: 1, existence: CreateCondition, expectedVersion: null, condition, allowVersionAttribute: false);

    /// <summary>Replaces an existing item if its version matches; the new item gets <c>version = expected + 1</c>.</summary>
    public DynamoWrite Replace(string table, DynamoItemKey key, IReadOnlyDictionary<string, AttributeValue> attributes, long expectedVersion, DynamoCondition? condition = null) =>
        Put(table, key, attributes, version: expectedVersion + 1, existence: $"attribute_exists({PkName})", expectedVersion, condition, allowVersionAttribute: false);

    /// <summary>Puts an item whether or not it exists — only for the F5 cases.</summary>
    public DynamoWrite Upsert(string table, DynamoItemKey key, IReadOnlyDictionary<string, AttributeValue> attributes, IntentionalUpsert reason, DynamoCondition? condition = null)
    {
        EnsureDefined(reason);
        return Put(table, key, attributes, version: null, existence: null, expectedVersion: null, condition, allowVersionAttribute: true);
    }

    /// <summary>
    /// Updates an existing item (<c>attribute_exists</c>). With <paramref name="expectedVersion"/>, the update
    /// also requires that version and increments it.
    /// </summary>
    public DynamoWrite Update(string table, DynamoItemKey key, DynamoUpdate update, long? expectedVersion = null, DynamoCondition? condition = null) =>
        BuildUpdate(table, key, update, expectedVersion, mustExist: true, condition);

    /// <summary>Update that may create the item — only for the F5 cases (e.g. a counter's first increment).</summary>
    public DynamoWrite UpsertUpdate(string table, DynamoItemKey key, DynamoUpdate update, IntentionalUpsert reason, DynamoCondition? condition = null)
    {
        EnsureDefined(reason);
        return BuildUpdate(table, key, update, expectedVersion: null, mustExist: false, condition);
    }

    public DynamoWrite Delete(string table, DynamoItemKey key, DynamoCondition? condition = null)
    {
        var (tableName, keyMap, global) = TargetOf(table, key);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var values = new Dictionary<string, AttributeValue>(StringComparer.Ordinal);
        var parts = new List<string>();
        if (global)
        {
            names[PkName] = DynamoKeys.Pk;
            OwnerCondition(names, values, parts, mayCreate: true); // deleting a missing item changes nothing
        }

        var expression = Combine(names, values, condition, parts);
        return new DynamoWrite(new TransactWriteItem
        {
            Delete = new Delete
            {
                TableName = tableName,
                Key = keyMap,
                ConditionExpression = expression,
                ExpressionAttributeNames = names.Count > 0 ? names : null,
                ExpressionAttributeValues = values.Count > 0 ? values : null,
            },
        });
    }

    /// <summary>A condition on another item, for transactions (e.g. the tenant guard).</summary>
    public DynamoWrite ConditionCheck(string table, DynamoItemKey key, DynamoCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var (tableName, keyMap, global) = TargetOf(table, key);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var values = new Dictionary<string, AttributeValue>(StringComparer.Ordinal);
        var parts = new List<string>();
        if (global)
        {
            names[PkName] = DynamoKeys.Pk;
            OwnerCondition(names, values, parts, mayCreate: true);
        }

        var expression = Combine(names, values, condition, parts)!;
        return new DynamoWrite(new TransactWriteItem
        {
            ConditionCheck = new ConditionCheck
            {
                TableName = tableName,
                Key = keyMap,
                ConditionExpression = expression,
                ExpressionAttributeNames = names.Count > 0 ? names : null,
                ExpressionAttributeValues = values.Count > 0 ? values : null,
            },
        });
    }

    /// <summary>Runs one prepared write. Condition failures surface as <see cref="ConditionalCheckFailedException"/>.</summary>
    public async Task ExecuteAsync(DynamoWrite write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var item = write.Item;
        if (item.Put is { } put)
        {
            await dynamo.PutItemAsync(new PutItemRequest
            {
                TableName = put.TableName,
                Item = put.Item,
                ConditionExpression = put.ConditionExpression,
                ExpressionAttributeNames = put.ExpressionAttributeNames,
                ExpressionAttributeValues = put.ExpressionAttributeValues,
            }, cancellationToken).ConfigureAwait(false);
        }
        else if (item.Update is { } update)
        {
            await dynamo.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = update.TableName,
                Key = update.Key,
                UpdateExpression = update.UpdateExpression,
                ConditionExpression = update.ConditionExpression,
                ExpressionAttributeNames = update.ExpressionAttributeNames,
                ExpressionAttributeValues = update.ExpressionAttributeValues,
            }, cancellationToken).ConfigureAwait(false);
        }
        else if (item.Delete is { } delete)
        {
            await dynamo.DeleteItemAsync(new DeleteItemRequest
            {
                TableName = delete.TableName,
                Key = delete.Key,
                ConditionExpression = delete.ConditionExpression,
                ExpressionAttributeNames = delete.ExpressionAttributeNames,
                ExpressionAttributeValues = delete.ExpressionAttributeValues,
            }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await TransactAsync([write], clientRequestToken: null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// All-or-nothing write of up to 100 prepared writes (e.g. state change + outbox item, principle 13).
    /// A failed condition cancels the whole transaction (<see cref="TransactionCanceledException"/>).
    /// </summary>
    public async Task TransactAsync(IReadOnlyList<DynamoWrite> writes, string? clientRequestToken = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writes);
        if (writes.Count is 0 or > MaxTransactionItems)
        {
            throw new ArgumentException($"A transaction needs 1–{MaxTransactionItems} writes.", nameof(writes));
        }

        await dynamo.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = [.. writes.Select(w => w.Item)],
            ClientRequestToken = clientRequestToken,
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Purge deletes (doc 07 §7.3 step 4.2, TI-9): keys de-duplicated, batches of 25, unprocessed items and
    /// throttling retried with exponential back-off and jitter; after <see cref="MaxBatchAttempts"/> attempts
    /// a <see cref="DynamoBatchIncompleteException"/> is thrown. Returns the number of keys deleted.
    /// </summary>
    public async Task<int> DeleteBatchAsync(string table, IEnumerable<DynamoItemKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var distinct = keys.Distinct().ToList();
        var tableName = options.Value.TableName(tables.Get(table).Name);
        var requests = distinct.Select(k => new WriteRequest { DeleteRequest = new DeleteRequest { Key = Target(table, k).Key } }).ToList();

        foreach (var chunk in requests.Chunk(BatchSize))
        {
            var pending = new Dictionary<string, List<WriteRequest>>(StringComparer.Ordinal) { [tableName] = [.. chunk] };
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var response = await dynamo.BatchWriteItemAsync(new BatchWriteItemRequest { RequestItems = pending }, cancellationToken).ConfigureAwait(false);
                    if (response.UnprocessedItems is not { Count: > 0 } unprocessed || unprocessed.Values.All(v => v.Count == 0))
                    {
                        break;
                    }

                    pending = unprocessed;
                }
                catch (AmazonDynamoDBException e) when (ThrottlingCodes.Contains(e.ErrorCode ?? string.Empty) || e is ProvisionedThroughputExceededException or RequestLimitExceededException)
                {
                    // Retried below with back-off, like unprocessed items.
                }

                if (attempt >= MaxBatchAttempts)
                {
                    throw new DynamoBatchIncompleteException($"Batch delete on {table} did not complete after {MaxBatchAttempts} attempts.");
                }

                await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        return distinct.Count;
    }

    private DynamoWrite Put(
        string table, DynamoItemKey key, IReadOnlyDictionary<string, AttributeValue> attributes, long? version, string? existence,
        long? expectedVersion, DynamoCondition? condition, bool allowVersionAttribute)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        var (tableName, keyMap, global) = TargetOf(table, key);
        foreach (var name in attributes.Keys)
        {
            EnsureCallerAttribute(name, allowVersion: allowVersionAttribute);
        }

        ValidateIndexKeys(attributes);
        var item = new Dictionary<string, AttributeValue>(attributes, StringComparer.Ordinal)
        {
            [DynamoKeys.Pk] = keyMap[DynamoKeys.Pk],
            [DynamoKeys.Sk] = keyMap[DynamoKeys.Sk],
            [DynamoKeys.TenantPk] = new(TenantPk()),
            [DynamoKeys.TenantSk] = new(DynamoKeys.TenantSortKey(key)),
        };
        if (version is { } v)
        {
            item[DynamoKeys.Version] = Number(v);
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var values = new Dictionary<string, AttributeValue>(StringComparer.Ordinal);
        var parts = new List<string>();
        if (existence is not null)
        {
            names[PkName] = DynamoKeys.Pk;
            parts.Add(existence);
        }

        if (expectedVersion is { } expected)
        {
            names[VersionName] = DynamoKeys.Version;
            values[":w_ver"] = Number(expected);
            parts.Add($"{VersionName} = :w_ver");
        }

        if (global && existence != CreateCondition)
        {
            // A create needs nothing more (attribute_not_exists); a replace or upsert only of this tenant's item.
            names[PkName] = DynamoKeys.Pk;
            OwnerCondition(names, values, parts, mayCreate: existence is null);
        }

        var expression = Combine(names, values, condition, parts);
        return new DynamoWrite(new TransactWriteItem
        {
            Put = new Put
            {
                TableName = tableName,
                Item = item,
                ConditionExpression = expression,
                ExpressionAttributeNames = names.Count > 0 ? names : null,
                ExpressionAttributeValues = values.Count > 0 ? values : null,
            },
        });
    }

    private DynamoWrite BuildUpdate(string table, DynamoItemKey key, DynamoUpdate update, long? expectedVersion, bool mustExist, DynamoCondition? condition)
    {
        ArgumentNullException.ThrowIfNull(update);
        var (tableName, keyMap, global) = TargetOf(table, key);
        foreach (var name in update.Attributes)
        {
            EnsureCallerAttribute(name, allowVersion: expectedVersion is null);
        }

        ValidateIndexKeys(update.Sets.ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal));

        var names = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TenantPkName] = DynamoKeys.TenantPk,
            [TenantSkName] = DynamoKeys.TenantSk,
        };
        var values = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            [":w_tpk"] = new(TenantPk()),
            [":w_tsk"] = new(DynamoKeys.TenantSortKey(key)),
        };

        // TI-1: an update can never leave an item without tenant tags, even if it creates it.
        var sets = new List<string> { $"{TenantPkName} = if_not_exists({TenantPkName}, :w_tpk)", $"{TenantSkName} = if_not_exists({TenantSkName}, :w_tsk)" };
        var adds = new List<string>();
        var removes = new List<string>();
        var index = 0;
        foreach (var (name, value) in update.Sets)
        {
            names[$"#w{index}"] = name;
            values[$":w{index}"] = value;
            sets.Add($"#w{index} = :w{index}");
            index++;
        }

        foreach (var (name, value) in update.Adds)
        {
            names[$"#w{index}"] = name;
            values[$":w{index}"] = value;
            adds.Add($"#w{index} :w{index}");
            index++;
        }

        foreach (var name in update.Removes)
        {
            names[$"#w{index}"] = name;
            removes.Add($"#w{index}");
            index++;
        }

        var conditions = new List<string>();
        if (mustExist)
        {
            names[PkName] = DynamoKeys.Pk;
            conditions.Add($"attribute_exists({PkName})");
        }

        if (expectedVersion is { } expected)
        {
            names[VersionName] = DynamoKeys.Version;
            values[":w_ver"] = Number(expected);
            values[":w_vnext"] = Number(expected + 1);
            conditions.Add($"{VersionName} = :w_ver");
            sets.Add($"{VersionName} = :w_vnext");
        }

        if (global)
        {
            names[PkName] = DynamoKeys.Pk;
            OwnerCondition(names, values, conditions, mayCreate: !mustExist);
        }

        var expression = new StringBuilder("SET ").AppendJoin(", ", sets);
        if (adds.Count > 0)
        {
            expression.Append(" ADD ").AppendJoin(", ", adds);
        }

        if (removes.Count > 0)
        {
            expression.Append(" REMOVE ").AppendJoin(", ", removes);
        }

        var conditionExpression = Combine(names, values, condition, conditions);
        return new DynamoWrite(new TransactWriteItem
        {
            Update = new Update
            {
                TableName = tableName,
                Key = keyMap,
                UpdateExpression = expression.ToString(),
                ConditionExpression = conditionExpression,
                ExpressionAttributeNames = names,
                ExpressionAttributeValues = values,
            },
        });
    }

    /// <summary>Validates the table and key, checks tenant ownership and returns the physical table name and key map.</summary>
    private (string TableName, Dictionary<string, AttributeValue> Key) Target(string table, DynamoItemKey key)
    {
        var (tableName, keyMap, _) = TargetOf(table, key);
        return (tableName, keyMap);
    }

    /// <summary>
    /// As <see cref="Target"/>, and whether the key is a global partition (<c>QR#</c>, <c>ROUTE#</c>): such an item is
    /// changed only if its <c>TENANT_PK</c> is the current tenant's (slice 6e, TI-1 extended), so a tenant that learns
    /// another tenant's code can't touch it.
    /// </summary>
    private (string TableName, Dictionary<string, AttributeValue> Key, bool Global) TargetOf(string table, DynamoItemKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var definition = tables.Get(table);
        DynamoKeys.ValidateKey(key.Pk, DynamoKeys.Pk);
        DynamoKeys.ValidateKey(key.Sk, DynamoKeys.Sk);
        DynamoKeys.TenantSortKey(key);

        var tenantId = TenantId();
        var global = definition.GlobalKeyPrefixes.Any(p => key.Pk.StartsWith(p, StringComparison.Ordinal));
        if (!global && !DynamoKeys.BelongsToTenant(key.Pk, tenantId))
        {
            throw new DynamoKeyException($"Partition key doesn't belong to the current tenant (doc 07 §4).");
        }

        return (options.Value.TableName(definition.Name), new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            [DynamoKeys.Pk] = new(key.Pk),
            [DynamoKeys.Sk] = new(key.Sk),
        }, global);
    }

    /// <summary>A global item may only be changed by its tenant: <c>TENANT_PK = :w_owner</c> (or absent, where the write may create it).</summary>
    private void OwnerCondition(Dictionary<string, string> names, Dictionary<string, AttributeValue> values, List<string> parts, bool mayCreate)
    {
        names[TenantPkName] = DynamoKeys.TenantPk;
        values[":w_owner"] = new(TenantPk());
        parts.Add(mayCreate ? $"(attribute_not_exists({PkName}) OR {TenantPkName} = :w_owner)" : $"{TenantPkName} = :w_owner");
    }

    private Guid TenantId() =>
        tenantContext.TenantId ?? throw new InvalidOperationException("DynamoDB writes need a tenant context (ITenantContext.TenantId).");

    private string TenantPk() => DynamoKeys.TenantPartition(TenantId());

    private static void EnsureCallerAttribute(string name, bool allowVersion)
    {
        if (string.IsNullOrEmpty(name))
        {
            throw new DynamoKeyException("Attribute names can't be empty.");
        }

        if (DynamoKeys.WriterOwned.Contains(name))
        {
            throw new DynamoKeyException($"'{name}' is set only by DynamoItemWriter (TI-1).");
        }

        if (!allowVersion && name == DynamoKeys.Version)
        {
            throw new DynamoKeyException($"'{DynamoKeys.Version}' is managed by the writer for versioned writes (doc 07 principle 4).");
        }
    }

    /// <summary>GSI partition keys follow the key rules; GSI sort keys may hold F6-normalized names but must fit 1,024 bytes.</summary>
    private static void ValidateIndexKeys(IReadOnlyDictionary<string, AttributeValue> attributes)
    {
        foreach (var name in new[] { DynamoKeys.Gsi1Pk, DynamoKeys.Gsi2Pk })
        {
            if (attributes.TryGetValue(name, out var value))
            {
                DynamoKeys.ValidateKey(value.S ?? throw new DynamoKeyException($"{name} must be a string."), name);
            }
        }

        foreach (var name in new[] { DynamoKeys.Gsi1Sk, DynamoKeys.Gsi2Sk })
        {
            if (attributes.TryGetValue(name, out var value)
                && (value.S is not { Length: > 0 } s || Encoding.UTF8.GetByteCount(s) > DynamoKeys.MaxKeyBytes))
            {
                throw new DynamoKeyException($"{name} must be a non-empty string of at most {DynamoKeys.MaxKeyBytes} bytes.");
            }
        }
    }

    /// <summary>Merges the caller's condition into the writer's parts; rejects placeholders reserved for the writer.</summary>
    private static string? Combine(
        Dictionary<string, string> names, Dictionary<string, AttributeValue> values, DynamoCondition? condition, List<string>? parts = null)
    {
        parts ??= [];
        if (condition is not null)
        {
            if (string.IsNullOrWhiteSpace(condition.Expression))
            {
                throw new ArgumentException("A condition needs an expression.", nameof(condition));
            }

            foreach (var (placeholder, name) in condition.Names ?? new Dictionary<string, string>())
            {
                if (placeholder.StartsWith("#w", StringComparison.Ordinal))
                {
                    throw new DynamoKeyException($"Placeholder {placeholder} is reserved for the writer.");
                }

                names[placeholder] = name;
            }

            foreach (var (placeholder, value) in condition.Values ?? new Dictionary<string, AttributeValue>())
            {
                if (placeholder.StartsWith(":w", StringComparison.Ordinal))
                {
                    throw new DynamoKeyException($"Placeholder {placeholder} is reserved for the writer.");
                }

                values[placeholder] = value;
            }

            parts.Add($"({condition.Expression})");
        }

        return parts.Count == 0 ? null : string.Join(" AND ", parts);
    }

    private static void EnsureDefined(IntentionalUpsert reason)
    {
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "Not an approved intentional upsert (F5).");
        }
    }

    private static AttributeValue Number(long value) => new() { N = value.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    private static TimeSpan Backoff(int attempt)
    {
        var baseMs = Math.Min(5000, 50 * (1 << Math.Min(attempt, 10)));
        return TimeSpan.FromMilliseconds(baseMs / 2 + Random.Shared.Next(baseMs / 2 + 1)); // exponential with jitter
    }
}
