using System.Globalization;
using System.Text;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.Media.Domain;
using Microsoft.Extensions.Options;

namespace MenuX.Media.Infrastructure;

/// <summary>The tenant's storage counters changed underneath a guarded write (quota guard or reconciliation).</summary>
public sealed class StorageQuotaExceededException : Exception
{
    public StorageQuotaExceededException()
        : base("The tenant's storage limit would be exceeded.")
    {
    }

    public StorageQuotaExceededException(string message)
        : base(message)
    {
    }

    public StorageQuotaExceededException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A list cursor that wasn't issued for this tenant, or was tampered with.</summary>
public sealed class InvalidMediaCursorException : Exception
{
    public InvalidMediaCursorException()
        : base("Invalid cursor.")
    {
    }

    public InvalidMediaCursorException(string message)
        : base(message)
    {
    }

    public InvalidMediaCursorException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Media table access (doc 07 §3.5). Asset item <c>T#{t}</c> / <c>MEDIA#{assetId}</c>; usage item
/// <c>T#{t}</c> / <c>USAGE#STORAGE</c>. Every status change that affects stored bytes updates the usage
/// counters <b>in the same transaction</b>, guarded by the asset's version, so a retried or duplicated
/// request or message can never count bytes twice (FR-MEDIA-04). Writes go through
/// <see cref="DynamoItemWriter"/> only.
/// </summary>
public sealed class MediaStore(IAmazonDynamoDB dynamo, DynamoItemWriter writer, IOptions<DynamoOptions> options, ITenantContext tenant)
{
    public const string MessageProcessAsset = "media.process_asset";
    private const string AssetPrefix = "MEDIA";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Media access needs a tenant context.");

    private string TableName => options.Value.TableName(MediaTable.Name);

    private DynamoItemKey AssetKey(Guid assetId) => new(DynamoKeys.TenantPartition(TenantId), DynamoKeys.Key(AssetPrefix, assetId.ToString("D")));

    private DynamoItemKey UsageKey => new(DynamoKeys.TenantPartition(TenantId), DynamoKeys.Key("USAGE", "STORAGE"));

    /// <summary>S3 key of the uploaded source (private; never served).</summary>
    public static string SourceKey(Guid tenantId, Guid assetId) => $"t/{tenantId:D}/uploads/{assetId:D}/original";

    /// <summary>S3 key of a WebP rendition (private; guests read public copies of published photos, D7-10).</summary>
    public static string RenditionKey(Guid tenantId, Guid assetId, int width) =>
        string.Create(CultureInfo.InvariantCulture, $"{ProcessedPrefix(tenantId, assetId)}{width}.webp");

    public static string ProcessedPrefix(Guid tenantId, Guid assetId) => $"t/{tenantId:D}/processed/{assetId:D}/";

    /// <summary>All objects of one asset live under these two prefixes.</summary>
    public static IReadOnlyList<string> AssetPrefixes(Guid tenantId, Guid assetId) =>
        [$"t/{tenantId:D}/uploads/{assetId:D}/", ProcessedPrefix(tenantId, assetId)];

    public static string TenantPrefix(Guid tenantId) => $"t/{tenantId:D}/";

    // ---- reads -------------------------------------------------------------------------------------

    public async Task<MediaAsset?> GetAsync(Guid assetId, CancellationToken ct)
    {
        var key = AssetKey(assetId);
        var response = await dynamo.GetItemAsync(new GetItemRequest
        {
            TableName = TableName,
            Key = new() { [DynamoKeys.Pk] = new(key.Pk), [DynamoKeys.Sk] = new(key.Sk) },
            ConsistentRead = true,
        }, ct).ConfigureAwait(false);
        return response.IsItemSet && response.Item is { Count: > 0 } item ? Read(item) : null;
    }

    /// <summary>Assets newest first (IDs are UUIDv7), paged with an opaque cursor.</summary>
    public async Task<(IReadOnlyList<MediaAsset> Items, string? Cursor)> ListAsync(int limit, string? cursor, CancellationToken ct)
    {
        var response = await dynamo.QueryAsync(new QueryRequest
        {
            TableName = TableName,
            KeyConditionExpression = "#pk = :pk AND begins_with(#sk, :sk)",
            ExpressionAttributeNames = new() { ["#pk"] = DynamoKeys.Pk, ["#sk"] = DynamoKeys.Sk },
            ExpressionAttributeValues = new() { [":pk"] = new(DynamoKeys.TenantPartition(TenantId)), [":sk"] = new($"{AssetPrefix}#") },
            ScanIndexForward = false,
            Limit = limit,
            ConsistentRead = true,
            ExclusiveStartKey = DecodeCursor(cursor),
        }, ct).ConfigureAwait(false);
        var next = response.LastEvaluatedKey is { Count: > 0 } last ? EncodeCursor(last) : null;
        return ([.. (response.Items ?? []).Select(Read)], next);
    }

    /// <summary>Every asset of the tenant (reconciliation).</summary>
    public async Task<IReadOnlyList<MediaAsset>> ListAllAsync(CancellationToken ct)
    {
        var all = new List<MediaAsset>();
        string? cursor = null;
        do
        {
            var (page, next) = await ListAsync(500, cursor, ct).ConfigureAwait(false);
            all.AddRange(page);
            cursor = next;
        }
        while (cursor is not null);
        return all;
    }

    /// <summary>The usage counters and their revision (bumped by every counter change).</summary>
    public async Task<(StorageUsage Usage, long Revision)> GetUsageAsync(CancellationToken ct)
    {
        var key = UsageKey;
        var response = await dynamo.GetItemAsync(new GetItemRequest
        {
            TableName = TableName,
            Key = new() { [DynamoKeys.Pk] = new(key.Pk), [DynamoKeys.Sk] = new(key.Sk) },
            ConsistentRead = true,
        }, ct).ConfigureAwait(false);
        if (!response.IsItemSet || response.Item is not { Count: > 0 } item)
        {
            return (StorageUsage.Empty, 0);
        }

        return (new StorageUsage(Long(item, "storedBytes"), Long(item, "pendingBytes"), Long(item, "assetCount")), Long(item, "rev"));
    }

    /// <summary>Within the tenant: which of these assets exist (any status).</summary>
    public async Task<IReadOnlyDictionary<Guid, MediaAsset>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct, bool strict = false)
    {
        var found = new Dictionary<Guid, MediaAsset>();
        foreach (var chunk in ids.Distinct().Chunk(100))
        {
            var pending = new Dictionary<string, KeysAndAttributes>
            {
                [TableName] = new()
                {
                    Keys = [.. chunk.Select(id => AssetKey(id)).Select(k => new Dictionary<string, AttributeValue> { [DynamoKeys.Pk] = new(k.Pk), [DynamoKeys.Sk] = new(k.Sk) })],
                    ConsistentRead = true,
                },
            };
            for (var attempt = 0; pending.Count > 0 && attempt < 8; attempt++)
            {
                var response = await dynamo.BatchGetItemAsync(new BatchGetItemRequest { RequestItems = pending }, ct).ConfigureAwait(false);
                foreach (var asset in (response.Responses?.GetValueOrDefault(TableName) ?? []).Select(Read))
                {
                    found[asset.Id] = asset;
                }

                pending = response.UnprocessedKeys is { Count: > 0 } unprocessed ? unprocessed : [];
            }

            if (strict && pending.Count > 0)
            {
                // Publish build: a throttled read must never look like a missing image.
                throw new InvalidOperationException("Media batch read left keys unprocessed after 8 attempts.");
            }
        }

        return found;
    }

    // ---- writes ------------------------------------------------------------------------------------

    /// <summary>New asset awaiting its upload; a TTL removes it if the upload is never confirmed (MD1).</summary>
    public Task CreateAsync(MediaAsset asset, DateTimeOffset expireItemAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var attributes = Attributes(asset);
        attributes["ttl"] = new AttributeValue { N = expireItemAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) };
        return writer.ExecuteAsync(writer.Create(MediaTable.Name, AssetKey(asset.Id), attributes), ct);
    }

    /// <summary>
    /// Confirms the upload (MD2): awaiting → pending, counts the source as pending bytes and enqueues the
    /// processing message — one transaction. With <paramref name="maxTotalBeforeAdd"/> (a plan limit is
    /// configured) the usage item must not exceed it, so concurrent uploads can't overshoot the limit.
    /// Throws <see cref="ConditionalCheckFailedException"/> when the asset changed meanwhile and
    /// <see cref="StorageQuotaExceededException"/> when the guard fails.
    /// </summary>
    public async Task CompleteUploadAsync(MediaAsset asset, long sourceBytes, long? maxTotalBeforeAdd, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var now = DateTimeOffset.UtcNow;
        var assetWrite = writer.Update(MediaTable.Name, AssetKey(asset.Id), new DynamoUpdate()
            .Set("status", new(MediaStatus.Pending))
            .Set("sourceBytes", Number(sourceBytes))
            .Set("updatedAt", new(Iso(now)))
            .Remove("ttl"), asset.Version, StatusIs(MediaStatus.AwaitingUpload));
        var usage = UsageWrite(new UsageDelta(PendingBytes: sourceBytes), maxTotalBeforeAdd is long max
            ? new DynamoCondition("attribute_not_exists(#tb) OR #tb <= :max", new Dictionary<string, string> { ["#tb"] = "totalBytes" }, new Dictionary<string, AttributeValue> { [":max"] = Number(max) })
            : null);
        var outbox = DynamoOutbox.Message(writer, MediaTable.Name, new OutboundMessage(QueueNames.Media, MessageProcessAsset, TenantId, new ProcessAssetMessage(asset.Id)));
        await TransactAsync([assetWrite, usage, outbox], quotaIndex: 1, ct).ConfigureAwait(false);
    }

    /// <summary>Takes the processing lease (MD3): pending (or processing with an expired lease) → processing.</summary>
    public Task ClaimAsync(MediaAsset asset, string owner, DateTimeOffset leaseUntil, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return writer.ExecuteAsync(writer.Update(MediaTable.Name, AssetKey(asset.Id), new DynamoUpdate()
            .Set("status", new(MediaStatus.Processing))
            .Set("leaseOwner", new(owner))
            .Set("leaseUntil", new(Iso(leaseUntil)))
            .Set("attempts", Number(asset.Attempts + 1))
            .Set("updatedAt", new(Iso(DateTimeOffset.UtcNow))), asset.Version), ct);
    }

    /// <summary>Gives the lease back after a transient failure, so the retried message can claim it at once.</summary>
    public Task ReleaseAsync(MediaAsset claimed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claimed);
        return writer.ExecuteAsync(writer.Update(MediaTable.Name, AssetKey(claimed.Id), new DynamoUpdate()
            .Set("status", new(MediaStatus.Pending))
            .Remove("leaseOwner").Remove("leaseUntil")
            .Set("updatedAt", new(Iso(DateTimeOffset.UtcNow))), claimed.Version), ct);
    }

    /// <summary>processing → ready (MD4): pending bytes become stored bytes (source + renditions) in the same transaction.</summary>
    public Task MarkReadyAsync(MediaAsset claimed, int width, int height, IReadOnlyList<Rendition> renditions, long storedBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claimed);
        var assetWrite = writer.Update(MediaTable.Name, AssetKey(claimed.Id), new DynamoUpdate()
            .Set("status", new(MediaStatus.Ready))
            .Set("width", Number(width)).Set("height", Number(height))
            .Set("renditions", new(JsonSerializer.Serialize(renditions, Json)))
            .Set("storedBytes", Number(storedBytes))
            .Remove("leaseOwner").Remove("leaseUntil")
            .Set("updatedAt", new(Iso(DateTimeOffset.UtcNow))), claimed.Version);
        var usage = UsageWrite(new UsageDelta(StoredBytes: storedBytes, PendingBytes: -claimed.SourceBytes, AssetCount: 1), null);
        return TransactAsync([assetWrite, usage], quotaIndex: null, ct);
    }

    /// <summary>processing → rejected: the pending bytes are released (the source object is deleted by the caller).</summary>
    public Task MarkRejectedAsync(MediaAsset claimed, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claimed);
        var assetWrite = writer.Update(MediaTable.Name, AssetKey(claimed.Id), new DynamoUpdate()
            .Set("status", new(MediaStatus.Rejected))
            .Set("rejectReason", new(reason))
            .Set("storedBytes", Number(0))
            .Remove("leaseOwner").Remove("leaseUntil")
            .Set("updatedAt", new(Iso(DateTimeOffset.UtcNow))), claimed.Version);
        var usage = UsageWrite(new UsageDelta(PendingBytes: -claimed.SourceBytes), null);
        return TransactAsync([assetWrite, usage], quotaIndex: null, ct);
    }

    /// <summary>
    /// Deletes the asset item (FR-MEDIA-02); a ready asset's stored bytes are released in the same
    /// transaction. Pending and processing assets are refused by the caller.
    /// </summary>
    public Task DeleteAsync(MediaAsset asset, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var delete = writer.Delete(MediaTable.Name, AssetKey(asset.Id), new DynamoCondition(
            "#v = :v AND #s = :s",
            new Dictionary<string, string> { ["#v"] = DynamoKeys.Version, ["#s"] = "status" },
            new Dictionary<string, AttributeValue> { [":v"] = Number(asset.Version), [":s"] = new(asset.Status) }));
        if (asset.Status != MediaStatus.Ready)
        {
            return writer.ExecuteAsync(delete, ct); // nothing was counted
        }

        var usage = UsageWrite(new UsageDelta(StoredBytes: -asset.StoredBytes, AssetCount: -1), null);
        return TransactAsync([delete, usage], quotaIndex: null, ct);
    }

    /// <summary>
    /// Reconciliation repair: overwrites the counters with recomputed values, only if no counter change
    /// happened since <paramref name="expectedRevision"/> was read. Returns false when it lost that race.
    /// </summary>
    public async Task<bool> RepairUsageAsync(StorageUsage computed, long expectedRevision, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(computed);
        var condition = expectedRevision == 0
            ? new DynamoCondition("attribute_not_exists(#r) OR #r = :r", new Dictionary<string, string> { ["#r"] = "rev" }, new Dictionary<string, AttributeValue> { [":r"] = Number(0) })
            : new DynamoCondition("#r = :r", new Dictionary<string, string> { ["#r"] = "rev" }, new Dictionary<string, AttributeValue> { [":r"] = Number(expectedRevision) });
        try
        {
            await writer.ExecuteAsync(writer.UpsertUpdate(MediaTable.Name, UsageKey, new DynamoUpdate()
                .Set("entity", new("STORAGE_USAGE"))
                .Set("storedBytes", Number(computed.StoredBytes))
                .Set("pendingBytes", Number(computed.PendingBytes))
                .Set("totalBytes", Number(computed.TotalBytes))
                .Set("assetCount", Number(computed.AssetCount))
                .Set("rev", Number(expectedRevision + 1))
                .Set("reconciledAt", new(Iso(DateTimeOffset.UtcNow))), IntentionalUpsert.Counter, condition), ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private sealed record UsageDelta(long StoredBytes = 0, long PendingBytes = 0, long AssetCount = 0);

    private DynamoWrite UsageWrite(UsageDelta delta, DynamoCondition? condition) =>
        writer.UpsertUpdate(MediaTable.Name, UsageKey, new DynamoUpdate()
            .Set("entity", new("STORAGE_USAGE"))
            .Add("storedBytes", Number(delta.StoredBytes))
            .Add("pendingBytes", Number(delta.PendingBytes))
            .Add("totalBytes", Number(delta.StoredBytes + delta.PendingBytes))
            .Add("assetCount", Number(delta.AssetCount))
            .Add("rev", Number(1)), IntentionalUpsert.Counter, condition);

    private async Task TransactAsync(IReadOnlyList<DynamoWrite> writes, int? quotaIndex, CancellationToken ct)
    {
        try
        {
            await writer.TransactAsync(writes, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (TransactionCanceledException e)
        {
            var reasons = e.CancellationReasons ?? [];
            if (quotaIndex is int q && reasons.Count > q && reasons[q].Code == "ConditionalCheckFailed")
            {
                throw new StorageQuotaExceededException("The tenant's storage limit would be exceeded.", e);
            }

            if (reasons.Any(r => r.Code == "ConditionalCheckFailed"))
            {
                throw new ConditionalCheckFailedException("The asset changed meanwhile.", e);
            }

            throw;
        }
    }

    private static DynamoCondition StatusIs(string status) =>
        new("#s = :s", new Dictionary<string, string> { ["#s"] = "status" }, new Dictionary<string, AttributeValue> { [":s"] = new(status) });

    private static Dictionary<string, AttributeValue> Attributes(MediaAsset a)
    {
        var item = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("MEDIA"),
            ["assetId"] = new(a.Id.ToString("D")),
            ["status"] = new(a.Status),
            ["contentType"] = new(a.ContentType),
            ["declaredBytes"] = Number(a.DeclaredBytes),
            ["sourceBytes"] = Number(a.SourceBytes),
            ["storedBytes"] = Number(a.StoredBytes),
            ["sourceKey"] = new(a.SourceKey),
            ["uploadExpiresAt"] = new(Iso(a.UploadExpiresAt)),
            ["attempts"] = Number(a.Attempts),
            ["createdAt"] = new(Iso(a.CreatedAt)),
            ["updatedAt"] = new(Iso(a.UpdatedAt)),
        };
        if (a.CreatedBy is Guid by)
        {
            item["createdBy"] = new(by.ToString("D"));
        }

        return item;
    }

    private static MediaAsset Read(Dictionary<string, AttributeValue> i) => new()
    {
        Id = Guid.Parse(i["assetId"].S),
        Status = i["status"].S,
        ContentType = i["contentType"].S,
        DeclaredBytes = Long(i, "declaredBytes"),
        SourceBytes = Long(i, "sourceBytes"),
        StoredBytes = Long(i, "storedBytes"),
        SourceKey = i["sourceKey"].S,
        Width = i.TryGetValue("width", out var w) ? int.Parse(w.N, CultureInfo.InvariantCulture) : null,
        Height = i.TryGetValue("height", out var h) ? int.Parse(h.N, CultureInfo.InvariantCulture) : null,
        Renditions = i.TryGetValue("renditions", out var r) ? JsonSerializer.Deserialize<List<Rendition>>(r.S, Json) ?? [] : [],
        RejectReason = i.GetValueOrDefault("rejectReason")?.S,
        UploadExpiresAt = DateTimeOffset.Parse(i["uploadExpiresAt"].S, CultureInfo.InvariantCulture),
        LeaseOwner = i.GetValueOrDefault("leaseOwner")?.S,
        LeaseUntil = i.TryGetValue("leaseUntil", out var l) ? DateTimeOffset.Parse(l.S, CultureInfo.InvariantCulture) : null,
        Attempts = (int)Long(i, "attempts"),
        Version = Long(i, DynamoKeys.Version),
        CreatedAt = DateTimeOffset.Parse(i["createdAt"].S, CultureInfo.InvariantCulture),
        CreatedBy = i.TryGetValue("createdBy", out var c) ? Guid.Parse(c.S) : null,
        UpdatedAt = DateTimeOffset.Parse(i["updatedAt"].S, CultureInfo.InvariantCulture),
    };

    private static long Long(Dictionary<string, AttributeValue> item, string name) =>
        item.TryGetValue(name, out var v) && v.N is { } n ? long.Parse(n, CultureInfo.InvariantCulture) : 0;

    private static AttributeValue Number(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };

    private static string Iso(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static string EncodeCursor(Dictionary<string, AttributeValue> key) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Cursor(key[DynamoKeys.Pk].S, key[DynamoKeys.Sk].S))))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private Dictionary<string, AttributeValue>? DecodeCursor(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return null;
        }

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - (padded.Length % 4)) % 4);
            var value = JsonSerializer.Deserialize<Cursor>(Convert.FromBase64String(padded));
            if (value is null || value.Pk != DynamoKeys.TenantPartition(TenantId) || !value.Sk.StartsWith($"{AssetPrefix}#", StringComparison.Ordinal))
            {
                throw new InvalidMediaCursorException();
            }

            return new() { [DynamoKeys.Pk] = new(value.Pk), [DynamoKeys.Sk] = new(value.Sk) };
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            throw new InvalidMediaCursorException("Invalid cursor.", e);
        }
    }

    private sealed record Cursor(string Pk, string Sk);
}

/// <summary>Body of the <c>media.process_asset</c> message: identifiers only (ADR-18 §4).</summary>
public sealed record ProcessAssetMessage(Guid AssetId);
