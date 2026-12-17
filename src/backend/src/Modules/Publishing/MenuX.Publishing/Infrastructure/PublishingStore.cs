using System.Globalization;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.Publishing.Domain;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Infrastructure;

/// <summary>The job message on the <c>publishing</c> queue (identifiers only, ADR-18 §4).</summary>
public sealed record PublishJobRequestedMessage(Guid MenuId, Guid JobId);

/// <summary>
/// Publishing persistence (doc 07 §3.3, patterns P4, P5, P8, P9). Keys always come from
/// <see cref="ITenantContext"/>; reads are strongly consistent; writes are prepared through
/// <see cref="DynamoItemWriter"/> (ADR-09). Times compared in conditions are epoch milliseconds.
/// </summary>
public sealed partial class PublishingStore(IAmazonDynamoDB dynamo, DynamoItemWriter writer, IOptions<DynamoOptions> options, ITenantContext tenant)
{
    /// <summary>Message type of the job message on the <c>publishing</c> queue.</summary>
    public const string MessagePublishJobRequested = "publishing.publish_job_requested";

    /// <summary>D5-11: an idempotency key is honoured for 24 hours.</summary>
    public static readonly TimeSpan IdempotencyWindow = TimeSpan.FromHours(24);

    private const string CurrentSk = "CURRENT";
    private const string ActiveJobSk = "ACTIVEJOB";
    private const string JobPrefix = "JOB";
    private const string VersionPrefix = "VER";
    private const string IdempotencyPrefix = "IDEMP";
    private const string JobWorkPrefix = "WORK#JOB#";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string TableName => options.Value.TableName(PublishingTable.Name);

    public Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Publishing access needs a tenant context.");

    private string Root => DynamoKeys.TenantPartition(TenantId);

    // ---------------------------------------------------------------- reads

    public async Task<PublicationPointer?> GetCurrentAsync(Guid menuId, CancellationToken ct) =>
        await GetAsync(CurrentKey(menuId), ct).ConfigureAwait(false) is { } item ? ToPointer(menuId, item) : null;

    public async Task<ActiveJobLock?> GetActiveJobAsync(Guid menuId, CancellationToken ct) =>
        await GetAsync(ActiveJobKey(menuId), ct).ConfigureAwait(false) is { } item
            ? new ActiveJobLock(Guid.Parse(item["jobId"].S), item["type"].S, OptionalLong(item, "draftVersion"))
            : null;

    public async Task<PublishJob?> GetJobAsync(Guid menuId, Guid jobId, CancellationToken ct) =>
        await GetAsync(JobKey(menuId, jobId), ct).ConfigureAwait(false) is { } item ? ToJob(item) : null;

    public async Task<IdempotencyRecord?> GetIdempotencyAsync(Guid menuId, string key, CancellationToken ct) =>
        await GetAsync(IdempotencyKey(menuId, key), ct).ConfigureAwait(false) is { } item
            ? new IdempotencyRecord(
                Guid.Parse(item["jobId"].S), Guid.Parse(item["userId"].S), Long(item["draftVersion"]), item["requestHash"].S,
                DateTimeOffset.FromUnixTimeMilliseconds(Long(item["expiresAt"])))
            : null;

    /// <summary>P5: published versions, newest first, one page; the cursor is the last returned publish number.</summary>
    public async Task<(IReadOnlyList<PublishedVersion> Versions, long? Next)> ListVersionsAsync(Guid menuId, long? before, int pageSize, CancellationToken ct)
    {
        var values = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            [":pk"] = new(MenuPartition(menuId)),
            [":lo"] = new(VersionPrefix + "#"),
            [":hi"] = new(before is long b ? VersionSk(b) : VersionPrefix + "#~"),
        };
        var response = await dynamo.QueryAsync(new QueryRequest
        {
            TableName = TableName,
            KeyConditionExpression = "#pk = :pk AND #sk BETWEEN :lo AND :hi",
            ExpressionAttributeNames = new() { ["#pk"] = DynamoKeys.Pk, ["#sk"] = DynamoKeys.Sk },
            ExpressionAttributeValues = values,
            ScanIndexForward = false,
            ConsistentRead = true,
            Limit = pageSize + 1,
        }, ct).ConfigureAwait(false);
        var versions = (response.Items ?? []).Select(ToVersion).Where(v => before is null || v.PublishNumber < before).ToList();
        var page = versions.Take(pageSize).ToList();
        return (page, versions.Count > pageSize ? page[^1].PublishNumber : null);
    }

    private async Task<Dictionary<string, AttributeValue>?> GetAsync(DynamoItemKey key, CancellationToken ct)
    {
        var response = await dynamo.GetItemAsync(new GetItemRequest { TableName = TableName, Key = ToKeyMap(key), ConsistentRead = true }, ct)
            .ConfigureAwait(false);
        return response.Item is { Count: > 0 } item ? item : null;
    }

    // ---------------------------------------------------------------- the request (P8, D5-11, D5-18)

    /// <summary>
    /// The request transaction, in this order: Put <c>ACTIVEJOB</c> (<c>attribute_not_exists</c>), Put
    /// <c>JOB#</c>, Put <c>IDEMP#</c> (<see cref="IdempotencyPut"/>), Put the outbox job message. Throws
    /// <see cref="TransactionCanceledException"/> whose reasons follow this order.
    /// </summary>
    public Task RequestPublishAsync(PublishJob job, string idempotencyKey, string requestHash, DateTimeOffset now, CancellationToken ct) =>
        writer.TransactAsync(
        [
            writer.Create(PublishingTable.Name, ActiveJobKey(job.MenuId), new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
            {
                ["entity"] = new("ACTIVEJOB"),
                ["jobId"] = new(job.Id.ToString("D")),
                ["type"] = new(job.Type),
                ["draftVersion"] = Number(job.DraftVersion!.Value),
                ["createdAt"] = Iso(now),
            }),
            writer.Create(PublishingTable.Name, JobKey(job.MenuId, job.Id), JobAttributes(job)),
            IdempotencyPut(job.MenuId, idempotencyKey, job.Id, job.RequestedBy, job.DraftVersion!.Value, requestHash, now),
            DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(
                QueueNames.Publishing, MessagePublishJobRequested, TenantId, new PublishJobRequestedMessage(job.MenuId, job.Id))),
        ], cancellationToken: ct);

    /// <summary>
    /// A joined request (D5-18): stores the new key for the active job of the same type and draft version, with
    /// the same condition as in the request transaction. Throws <see cref="ConditionalCheckFailedException"/>
    /// if an unexpired record for the key exists (a concurrent request with the same key).
    /// </summary>
    public Task StoreJoinedKeyAsync(Guid menuId, string idempotencyKey, Guid jobId, Guid userId, long draftVersion, string requestHash, DateTimeOffset now, CancellationToken ct) =>
        writer.ExecuteAsync(IdempotencyPut(menuId, idempotencyKey, jobId, userId, draftVersion, requestHash, now), ct);

    /// <summary>
    /// <c>attribute_not_exists(PK) OR expiresAt &lt; :now</c>: an expired key is replaced without depending on TTL
    /// deletion (D5-11). <c>ttl</c> only lets DynamoDB remove the item a day after it expired.
    /// </summary>
    private DynamoWrite IdempotencyPut(Guid menuId, string key, Guid jobId, Guid userId, long draftVersion, string requestHash, DateTimeOffset now)
    {
        var expires = now + IdempotencyWindow;
        return writer.Upsert(PublishingTable.Name, IdempotencyKey(menuId, key), new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("IDEMP"),
            ["jobId"] = new(jobId.ToString("D")),
            ["userId"] = new(userId.ToString("D")),
            ["draftVersion"] = Number(draftVersion),
            ["requestHash"] = new(requestHash),
            ["expiresAt"] = Number(expires.ToUnixTimeMilliseconds()),
            ["ttl"] = Number((expires + TimeSpan.FromDays(1)).ToUnixTimeSeconds()),
        }, IntentionalUpsert.IdempotencyKey, new DynamoCondition(
            "attribute_not_exists(#ipk) OR #iexp < :inow",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["#ipk"] = DynamoKeys.Pk, ["#iexp"] = "expiresAt" },
            new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":inow"] = Number(now.ToUnixTimeMilliseconds()) }));
    }

    // ---------------------------------------------------------------- attributes

    private static Dictionary<string, AttributeValue> JobAttributes(PublishJob job)
    {
        var attributes = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("JOB"),
            ["jobId"] = new(job.Id.ToString("D")),
            ["menuId"] = new(job.MenuId.ToString("D")),
            ["type"] = new(job.Type),
            ["status"] = new(job.Status),
            ["attempt"] = Number(job.Attempt),
            ["requestedBy"] = new(job.RequestedBy.ToString("D")),
            ["createdAt"] = Iso(job.CreatedAt),
            ["updatedAt"] = Iso(job.UpdatedAt),
            [DynamoKeys.Gsi2Pk] = new(JobWorkPrefix + job.Status),
            [DynamoKeys.Gsi2Sk] = new($"{Iso(job.UpdatedAt).S}#{job.Id:D}"),
        };
        if (job.DraftVersion is long draftVersion)
        {
            attributes["draftVersion"] = Number(draftVersion);
        }

        return attributes;
    }

    private static PublishJob ToJob(Dictionary<string, AttributeValue> a) => new(
        Guid.Parse(a["jobId"].S),
        Guid.Parse(a["menuId"].S),
        a["type"].S,
        a["status"].S,
        OptionalLong(a, "draftVersion"),
        OptionalLong(a, "sourceChangeSeq"),
        OptionalLong(a, "expectedRevision"),
        a.TryGetValue("leaseToken", out var token) ? token.S : null,
        OptionalLong(a, "leaseUntil") is long until ? DateTimeOffset.FromUnixTimeMilliseconds(until) : null,
        (int)Long(a["attempt"]),
        a.TryGetValue("errors", out var errors) ? JsonSerializer.Deserialize<List<PublishError>>(errors.S, Json) ?? [] : [],
        OptionalLong(a, "publishNumber"),
        Guids(a, "affectedLocations"),
        Guid.Parse(a["requestedBy"].S),
        DateTimeOffset.Parse(a["createdAt"].S, CultureInfo.InvariantCulture),
        DateTimeOffset.Parse(a["updatedAt"].S, CultureInfo.InvariantCulture));

    private static PublicationPointer ToPointer(Guid menuId, Dictionary<string, AttributeValue> a) => new(
        menuId,
        a["status"].S,
        Long(a["publishNumber"]),
        Long(a["pointerRevision"]),
        a["snapshotKey"].S,
        a["checksum"].S,
        Long(a["sourceDraftVersion"]),
        Long(a["sourceChangeSeq"]),
        Long(a["liveDraftVersion"]),
        Guids(a, "locationIds"),
        a.TryGetValue("schedule", out var schedule) ? schedule.S : null,
        DateTimeOffset.Parse(a["publishedAt"].S, CultureInfo.InvariantCulture),
        Guid.Parse(a["publishedBy"].S),
        Guid.Parse(a["jobId"].S));

    private static PublishedVersion ToVersion(Dictionary<string, AttributeValue> a) => new(
        Long(a["publishNumber"]),
        a["snapshotKey"].S,
        a["checksum"].S,
        Long(a["sourceDraftVersion"]),
        Long(a["sourceChangeSeq"]),
        Guids(a, "locationIds"),
        a.TryGetValue("schedule", out var schedule) ? schedule.S : null,
        (int)Long(a["itemCount"]),
        DateTimeOffset.Parse(a["publishedAt"].S, CultureInfo.InvariantCulture),
        Guid.Parse(a["publishedBy"].S),
        Guid.Parse(a["jobId"].S));

    // ---------------------------------------------------------------- keys and values

    private string MenuPartition(Guid menuId) => $"{Root}#{DynamoKeys.Key("M", menuId.ToString("D"))}";

    private string LocationPartition(Guid locationId) => $"{Root}#{DynamoKeys.Key("L", locationId.ToString("D"))}";

    private DynamoItemKey CurrentKey(Guid menuId) => new(MenuPartition(menuId), CurrentSk);

    private DynamoItemKey ActiveJobKey(Guid menuId) => new(MenuPartition(menuId), ActiveJobSk);

    private DynamoItemKey JobKey(Guid menuId, Guid jobId) => new(MenuPartition(menuId), DynamoKeys.Key(JobPrefix, jobId.ToString("D")));

    private DynamoItemKey VersionKey(Guid menuId, long publishNumber) => new(MenuPartition(menuId), VersionSk(publishNumber));

    private DynamoItemKey IdempotencyKey(Guid menuId, string key) => new(MenuPartition(menuId), DynamoKeys.Key(IdempotencyPrefix, key));

    private DynamoItemKey PubKey(Guid locationId, Guid menuId) => new(LocationPartition(locationId), DynamoKeys.Key("PUB", menuId.ToString("D")));

    private DynamoItemKey ManifestKey(Guid locationId) => new(LocationPartition(locationId), "MANIFEST");

    /// <summary><c>VER#{n}</c>, zero-padded to 10 digits so the sort key orders numerically.</summary>
    private static string VersionSk(long publishNumber) => $"{VersionPrefix}#{publishNumber.ToString("D10", CultureInfo.InvariantCulture)}";

    private static Dictionary<string, AttributeValue> ToKeyMap(DynamoItemKey key) => new(StringComparer.Ordinal)
    {
        [DynamoKeys.Pk] = new(key.Pk),
        [DynamoKeys.Sk] = new(key.Sk),
    };

    private static AttributeValue Number(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };

    private static AttributeValue Iso(DateTimeOffset value) => new(value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

    private static long Long(AttributeValue value) => long.Parse(value.N, CultureInfo.InvariantCulture);

    private static long? OptionalLong(Dictionary<string, AttributeValue> a, string name) => a.TryGetValue(name, out var v) && v.N is not null ? Long(v) : null;

    private static AttributeValue GuidList(IEnumerable<Guid> ids) =>
        new() { L = [.. ids.Order().Select(id => new AttributeValue(id.ToString("D")))] };

    private static List<Guid> Guids(Dictionary<string, AttributeValue> a, string name) =>
        a.TryGetValue(name, out var v) && v.L is { } list ? [.. list.Select(x => Guid.Parse(x.S))] : [];
}
