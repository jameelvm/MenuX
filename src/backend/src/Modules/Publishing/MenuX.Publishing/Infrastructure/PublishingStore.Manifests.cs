using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Publishing.Contracts;
using MenuX.Publishing.Domain;

namespace MenuX.Publishing.Infrastructure;

/// <summary>The manifest job message on the <c>publishing</c> queue (identifiers only).</summary>
public sealed record ManifestDirtyMessage(Guid LocationId);

/// <summary>A job waiting for a location's manifest (stored in <c>MANIFEST.waitingJobs</c>).</summary>
public sealed record WaitingJob(Guid MenuId, Guid JobId);

/// <summary>Jobs whose last awaited manifest may just have been built (D5-19).</summary>
public sealed record LiveCheckMessage(IReadOnlyList<WaitingJob> Jobs);

/// <summary>A location's <c>MANIFEST</c> state (P10).</summary>
/// <param name="DirtyVersion">The generation (D5-9): every marking adds 1.</param>
/// <param name="WaitingJobs">
/// Every job that marked this location since the last successful build — a set, so several jobs can wait at once.
/// Only markings add to it and each one changes <see cref="DirtyVersion"/>, so a clear conditional on the
/// generation removes exactly the jobs that were read with it.
/// </param>
public sealed record ManifestState(
    Guid LocationId, long DirtyVersion, long? BuiltVersion, long? BuiltStatusVersion, bool Dirty,
    string? BuildLeaseOwner, DateTimeOffset? BuildLeaseUntil, string? BuiltETag, IReadOnlyList<WaitingJob> WaitingJobs,
    string? BuiltInputs = null);

/// <summary>What a successful build stores at its clear; <see cref="Inputs"/>: <see cref="Domain.ManifestDocument.Inputs"/>.</summary>
public sealed record ManifestBuilt(long Version, string ETag, long StatusVersion, DateTimeOffset At, string Inputs);

/// <summary>Per-location manifest state and the COMMITTED → LIVE transition (doc 04 §4.1; P6, P10; D5-9, D5-13, D5-19).</summary>
public sealed partial class PublishingStore
{
    /// <summary>Message type of the manifest job message on the <c>publishing</c> queue.</summary>
    public const string MessageManifestDirty = "publishing.manifest_dirty";

    /// <summary>Message type of the LIVE check on the <c>publishing</c> queue.</summary>
    public const string MessageLiveCheck = "publishing.live_check";

    private const string ManifestWorkPartition = "WORK#MANIFEST";
    private const int MarkAttempts = 10;
    private const int BatchGetLimit = 100;

    /// <summary>The location's <c>MANIFEST</c> state, or null if it was never marked (or was purged).</summary>
    public async Task<ManifestState?> GetManifestAsync(Guid locationId, CancellationToken ct) =>
        await GetAsync(ManifestKey(locationId), ct).ConfigureAwait(false) is { } item
            ? new ManifestState(
                locationId, Long(item["dirtyVersion"]), OptionalLong(item, "builtVersion"), OptionalLong(item, "builtStatusVersion"),
                item.TryGetValue("dirty", out var dirty) && dirty.BOOL == true,
                item.TryGetValue("buildLeaseOwner", out var owner) ? owner.S : null,
                OptionalLong(item, "buildLeaseUntil") is long until ? DateTimeOffset.FromUnixTimeMilliseconds(until) : null,
                item.TryGetValue("builtETag", out var etag) ? etag.S : null,
                item.TryGetValue("waitingJobs", out var waiting) ? [.. (waiting.SS ?? []).Order(StringComparer.Ordinal).Select(ParseWaiting)] : [],
                item.TryGetValue("builtInputs", out var inputs) ? inputs.S : null)
            : null;

    // ---------------------------------------------------------------- marking

    /// <summary>
    /// P10 mark: <c>ADD dirtyVersion 1, SET dirty = true</c> and the WorkIndex attributes (an intended upsert:
    /// the first marking creates the item), with a <c>ManifestDirty</c> job message, in one transaction.
    /// </summary>
    public Task MarkManifestDirtyAsync(Guid locationId, string reason, DateTimeOffset now, CancellationToken ct) =>
        writer.TransactAsync(
        [
            writer.UpsertUpdate(PublishingTable.Name, ManifestKey(locationId), Mark(locationId, reason, now), IntentionalUpsert.Manifest),
            ManifestDirty(locationId),
        ], cancellationToken: ct);

    /// <summary>
    /// The marking for a committed job: also adds the job to <c>waitingJobs</c> and returns the exact generation this
    /// marking produced (conditional on the generation read before, retried on a race). It must be exact: a version
    /// read afterwards may belong to a later marking, whose build clears nothing for this job and so never triggers
    /// its LIVE check. The transaction checks that the job is still COMMITTED, so it can't create a
    /// <c>MANIFEST</c> item after the tenant's purge. Null if the job is gone or has ended.
    /// </summary>
    public async Task<long?> MarkManifestDirtyForJobAsync(Guid locationId, WaitingJob job, string reason, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        for (var attempt = 1; ; attempt++)
        {
            var seen = (await GetManifestAsync(locationId, ct).ConfigureAwait(false))?.DirtyVersion;
            var names = new Dictionary<string, string>(StringComparer.Ordinal) { ["#dv"] = "dirtyVersion" };
            var unchanged = seen is long version
                ? new DynamoCondition("#dv = :dv", names, new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":dv"] = Number(version) })
                : new DynamoCondition("attribute_not_exists(#dv)", names);
            try
            {
                await writer.TransactAsync(
                [
                    writer.UpsertUpdate(PublishingTable.Name, ManifestKey(locationId),
                        Mark(locationId, reason, now).Add("waitingJobs", new AttributeValue { SS = [Render(job)] }), IntentionalUpsert.Manifest, unchanged),
                    writer.ConditionCheck(PublishingTable.Name, JobKey(job.MenuId, job.JobId), StillCommitted()),
                    ManifestDirty(locationId),
                ], cancellationToken: ct).ConfigureAwait(false);
                return (seen ?? 0) + 1;
            }
            catch (TransactionCanceledException e) when (ConditionFailed(e, 1))
            {
                return null;
            }
            catch (TransactionCanceledException) when (attempt < MarkAttempts)
            {
                // Another marking or a clear came first: read the new generation and try again.
            }
        }
    }

    /// <summary>
    /// A new <c>ManifestDirty</c> message for a location that has been dirty since before <paramref name="stuckBefore"/>
    /// with no valid lease: its own message ended in the DLQ (doc 04 §4.1 step 5). One transaction, so a build that
    /// clears or claims first wins; <c>requeuedAt</c> limits it to one message per period. Adds no generation and
    /// keeps the mark time, so the age of the problem stays visible. Not an upsert. False if a condition failed.
    /// </summary>
    public async Task<bool> TryRequeueStuckManifestAsync(Guid locationId, DateTimeOffset now, DateTimeOffset stuckBefore, CancellationToken ct)
    {
        var requeue = writer.Update(PublishingTable.Name, ManifestKey(locationId), new DynamoUpdate()
            .Set("requeuedAt", Number(now.ToUnixTimeMilliseconds())),
            condition: new DynamoCondition(
                "#d = :true AND #since < :before AND (attribute_not_exists(#lu) OR #lu < :now) AND (attribute_not_exists(#rq) OR #rq < :beforeMs)",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["#d"] = "dirty", ["#since"] = DynamoKeys.Gsi2Sk, ["#lu"] = "buildLeaseUntil", ["#rq"] = "requeuedAt",
                },
                new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    [":true"] = new AttributeValue { BOOL = true },
                    [":before"] = Iso(stuckBefore),
                    [":now"] = Number(now.ToUnixTimeMilliseconds()),
                    [":beforeMs"] = Number(stuckBefore.ToUnixTimeMilliseconds()),
                }));
        try
        {
            await writer.TransactAsync([requeue, ManifestDirty(locationId)], cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (TransactionCanceledException e) when (ConditionFailed(e, 0))
        {
            return false;
        }
    }

    private static DynamoUpdate Mark(Guid locationId, string reason, DateTimeOffset now) => new DynamoUpdate()
        .Add("dirtyVersion", Number(1))
        .Set("entity", new("MANIFEST"))
        .Set("locationId", new(locationId.ToString("D")))
        .Set("dirty", new AttributeValue { BOOL = true })
        .Set("lastMarkReason", new(reason))
        .Set(DynamoKeys.Gsi2Pk, new(ManifestWorkPartition))
        .Set(DynamoKeys.Gsi2Sk, new($"{Iso(now).S}#{locationId:D}"));

    private DynamoWrite ManifestDirty(Guid locationId) => DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(
        QueueNames.Publishing, MessageManifestDirty, TenantId, new ManifestDirtyMessage(locationId)));

    // ---------------------------------------------------------------- the build lease (D5-9)

    /// <summary>
    /// Claim: <c>dirty = true</c> and no valid lease → <paramref name="owner"/>, a value never used by another claim.
    /// False if the condition failed. Never creates the item.
    /// </summary>
    public Task<bool> TryClaimManifestAsync(Guid locationId, string owner, DateTimeOffset now, DateTimeOffset until, CancellationToken ct) =>
        TryAsync(writer.Update(PublishingTable.Name, ManifestKey(locationId), new DynamoUpdate()
            .Set("buildLeaseOwner", new(owner))
            .Set("buildLeaseUntil", Number(until.ToUnixTimeMilliseconds())),
            condition: new DynamoCondition(
                "#d = :true AND (attribute_not_exists(#lu) OR #lu < :now)",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["#d"] = "dirty", ["#lu"] = "buildLeaseUntil" },
                new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    [":true"] = new AttributeValue { BOOL = true }, [":now"] = Number(now.ToUnixTimeMilliseconds()),
                })), ct);

    /// <summary>Renewal, only while this claim's lease is valid.</summary>
    public Task<bool> TryRenewManifestLeaseAsync(Guid locationId, string owner, DateTimeOffset now, DateTimeOffset until, CancellationToken ct) =>
        TryAsync(writer.Update(PublishingTable.Name, ManifestKey(locationId), new DynamoUpdate()
            .Set("buildLeaseUntil", Number(until.ToUnixTimeMilliseconds())),
            condition: new DynamoCondition(
                "#lo = :me AND #lu > :now",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["#lo"] = "buildLeaseOwner", ["#lu"] = "buildLeaseUntil" },
                new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":me"] = new(owner), [":now"] = Number(now.ToUnixTimeMilliseconds()) })), ct);

    /// <summary>
    /// Gives the lease back with the location still dirty; with <paramref name="enqueue"/>, a new
    /// <c>ManifestDirty</c> message in the same transaction. False if this claim no longer holds it.
    /// </summary>
    public async Task<bool> TryReleaseManifestAsync(Guid locationId, string owner, bool enqueue, CancellationToken ct)
    {
        var release = writer.Update(PublishingTable.Name, ManifestKey(locationId),
            new DynamoUpdate().Remove("buildLeaseOwner").Remove("buildLeaseUntil"), condition: LeaseOwner(owner));
        if (!enqueue)
        {
            return await TryAsync(release, ct).ConfigureAwait(false);
        }

        try
        {
            await writer.TransactAsync([release, ManifestDirty(locationId)], cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (TransactionCanceledException e) when (ConditionFailed(e, 0))
        {
            return false;
        }
    }

    /// <summary>
    /// The clear (D5-9 step 7, D5-19): conditional on the generation <b>and</b> the lease owner; not dirty, lease and
    /// waiting jobs removed, and — in the same transaction — one LIVE check for every job that was waiting, so no
    /// crash can separate the two. False if a condition failed; other cancellations are thrown.
    /// </summary>
    public async Task<bool> TryClearManifestAsync(ManifestState state, string owner, ManifestBuilt built, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(built);
        var clear = writer.Update(PublishingTable.Name, ManifestKey(state.LocationId), new DynamoUpdate()
            .Set("builtVersion", Number(built.Version))
            .Set("builtETag", new(built.ETag))
            .Set("builtStatusVersion", Number(built.StatusVersion))
            .Set("builtInputs", new(built.Inputs))
            .Set("builtAt", Iso(built.At))
            .Set("dirty", new AttributeValue { BOOL = false })
            .Remove("waitingJobs")
            .Remove("buildLeaseOwner")
            .Remove("buildLeaseUntil")
            .Remove(DynamoKeys.Gsi2Pk)
            .Remove(DynamoKeys.Gsi2Sk),
            condition: new DynamoCondition(
                "#dv = :v AND #lo = :me",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["#dv"] = "dirtyVersion", ["#lo"] = "buildLeaseOwner" },
                new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":v"] = Number(built.Version), [":me"] = new(owner) }));
        IReadOnlyList<DynamoWrite> writes = state.WaitingJobs.Count == 0
            ? [clear]
            : [clear, DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(
                QueueNames.Publishing, MessageLiveCheck, TenantId, new LiveCheckMessage(state.WaitingJobs)))];
        try
        {
            await writer.TransactAsync(writes, cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (TransactionCanceledException e) when (ConditionFailed(e, 0))
        {
            return false;
        }
    }

    /// <summary>
    /// LOST (D5-9): one more generation and a new message, so anything a stale builder may have written is rebuilt.
    /// Never touches the lease, the built fields or the waiting jobs. Not an upsert: false if the item is gone (purged).
    /// </summary>
    public async Task<bool> TryMarkLostAsync(Guid locationId, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            await writer.TransactAsync(
                [writer.Update(PublishingTable.Name, ManifestKey(locationId), Mark(locationId, "builder_lost_lease", now)), ManifestDirty(locationId)],
                cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (TransactionCanceledException e) when (ConditionFailed(e, 0))
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- what is live at a location (P6)

    /// <summary>
    /// The <c>CURRENT</c> pointers of the menus live at the location, by menu ID: <c>PUB#</c> items, then each
    /// <c>CURRENT</c>, all strongly consistent. Not one atomic read: a commit in between also marks the location,
    /// so this generation is rebuilt.
    /// </summary>
    public async Task<IReadOnlyList<PublicationPointer>> ListLiveMenusAsync(Guid locationId, CancellationToken ct)
    {
        var menuIds = new List<Guid>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = TableName,
                KeyConditionExpression = "#pk = :pk AND begins_with(#sk, :pub)",
                ExpressionAttributeNames = new() { ["#pk"] = DynamoKeys.Pk, ["#sk"] = DynamoKeys.Sk },
                ExpressionAttributeValues = new() { [":pk"] = new(LocationPartition(locationId)), [":pub"] = new("PUB#") },
                ConsistentRead = true,
                ExclusiveStartKey = start,
            }, ct).ConfigureAwait(false);
            menuIds.AddRange((page.Items ?? []).Select(i => Guid.Parse(i["menuId"].S)));
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);

        var pointers = new List<PublicationPointer>();
        foreach (var chunk in menuIds.Distinct().Chunk(BatchGetLimit))
        {
            var pending = new Dictionary<string, KeysAndAttributes>(StringComparer.Ordinal)
            {
                [TableName] = new() { ConsistentRead = true, Keys = [.. chunk.Select(id => ToKeyMap(CurrentKey(id)))] },
            };
            for (var attempt = 1; pending.Count > 0; attempt++)
            {
                var response = await dynamo.BatchGetItemAsync(new BatchGetItemRequest { RequestItems = pending }, ct).ConfigureAwait(false);
                if (response.Responses?.TryGetValue(TableName, out var items) == true)
                {
                    pointers.AddRange(items.Select(i => ToPointer(Guid.Parse(i["menuId"].S), i)));
                }

                pending = response.UnprocessedKeys ?? [];
                if (pending.Count > 0)
                {
                    if (attempt == MarkAttempts)
                    {
                        throw new TimeoutException("DynamoDB kept returning unprocessed keys.");
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), ct).ConfigureAwait(false);
                }
            }
        }

        return [.. pointers
            .Where(p => p.Status == PointerStatuses.Live && p.LocationIds.Contains(locationId))
            .OrderBy(p => p.MenuId.ToString("D"), StringComparer.Ordinal)];
    }

    // ---------------------------------------------------------------- COMMITTED → LIVE (D5-19)

    /// <summary>Stores the generations the job waits for, once; a duplicate event's later values are ignored.</summary>
    public Task<bool> TrySetAwaitVersionsAsync(PublishJob job, IReadOnlyDictionary<Guid, long> versions, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(versions);
        var committed = StillCommitted();
        return TryAsync(writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id), new DynamoUpdate()
            .Set("awaitVersions", new AttributeValue { M = versions.ToDictionary(v => v.Key.ToString("D"), v => Number(v.Value), StringComparer.Ordinal) })
            .Set("updatedAt", Iso(now)),
            condition: committed with
            {
                Expression = committed.Expression + " AND attribute_not_exists(#aw)",
                Names = new Dictionary<string, string>(committed.Names!, StringComparer.Ordinal) { ["#aw"] = "awaitVersions" },
            }), ct);
    }

    /// <summary>COMMITTED → LIVE with <c>MenuLive</c> in one transaction; false if the job isn't COMMITTED any more.</summary>
    public async Task<bool> TryMakeLiveAsync(PublishJob job, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        try
        {
            await writer.TransactAsync(
            [
                writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id), Terminal(JobStatuses.Live, [], now), condition: StillCommitted()),
                DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(QueueNames.Events, PublishingEvents.MenuLive, TenantId,
                    new MenuLiveEvent(job.MenuId, job.Id, job.Type, job.PublishNumber ?? 0))),
            ], cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (TransactionCanceledException e) when (ConditionFailed(e, 0))
        {
            return false;
        }
    }

    /// <summary>
    /// COMMITTED → FAILED <c>tenant_deleted</c>: the tenant is being deleted, so no manifest will be built. Writes
    /// nothing but the existing job item (no outbox record, nothing re-created after the purge).
    /// </summary>
    public Task<bool> TryEndForDeletedTenantAsync(WaitingJob job, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        return TryAsync(writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.JobId),
            Terminal(JobStatuses.Failed, [new(PublishErrorCodes.TenantDeleted, "This business is being deleted, so the menu wasn't made available.")], now),
            condition: StillCommitted()), ct);
    }

    // ---------------------------------------------------------------- helpers

    private static DynamoCondition StillCommitted() => new(
        "#st = :com",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["#st"] = "status" },
        new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":com"] = new(JobStatuses.Committed) });

    private static DynamoCondition LeaseOwner(string owner) => new(
        "#lo = :me",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["#lo"] = "buildLeaseOwner" },
        new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":me"] = new(owner) });

    private async Task<bool> TryAsync(DynamoWrite write, CancellationToken ct)
    {
        try
        {
            await writer.ExecuteAsync(write, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    private static bool ConditionFailed(TransactionCanceledException e, int index) =>
        e.CancellationReasons is { } reasons && index < reasons.Count && reasons[index].Code == "ConditionalCheckFailed";

    private static string Render(WaitingJob job) => string.Create(CultureInfo.InvariantCulture, $"{job.MenuId:D}/{job.JobId:D}");

    private static WaitingJob ParseWaiting(string value) =>
        new(Guid.Parse(value.AsSpan(0, 36), CultureInfo.InvariantCulture), Guid.Parse(value.AsSpan(37), CultureInfo.InvariantCulture));
}
