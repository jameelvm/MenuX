using System.Globalization;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.Publishing.Contracts;
using MenuX.Publishing.Domain;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Infrastructure;

/// <summary>The job message on the <c>publishing</c> queue (identifiers only, ADR-18 §4).</summary>
public sealed record PublishJobRequestedMessage(Guid MenuId, Guid JobId);

/// <summary>The manifest job message on the <c>publishing</c> queue (identifiers only).</summary>
public sealed record ManifestDirtyMessage(Guid LocationId);

/// <summary>A location's <c>MANIFEST</c> state (P10).</summary>
public sealed record ManifestState(Guid LocationId, long DirtyVersion, long? BuiltVersion, long? BuiltStatusVersion, bool Dirty);

/// <summary>What a PUBLISH commit writes (P9).</summary>
public sealed record PublishCommit(
    long ExpectedRevision, long PublishNumber, string SnapshotKey, string Checksum, long SourceChangeSeq,
    IReadOnlyList<Guid> LocationIds, IReadOnlyList<Guid> PreviousLocationIds, string? Schedule, int ItemCount, DateTimeOffset Now);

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

    // ---------------------------------------------------------------- the worker (doc 04 §4.1 steps 3–5; D5-18)

    /// <summary>
    /// Claim: <c>status = REQUESTED</c>, or <c>BUILDING</c> with an expired lease, and fewer than
    /// <paramref name="maxAttempts"/> attempts → BUILDING with a new <paramref name="leaseToken"/> (D5-18),
    /// <c>attempt + 1</c> and <c>expectedRevision</c>. False if the condition failed.
    /// </summary>
    public async Task<bool> TryClaimAsync(
        PublishJob job, string leaseOwner, string leaseToken, DateTimeOffset now, DateTimeOffset leaseUntil, long expectedRevision, int maxAttempts, CancellationToken ct)
    {
        try
        {
            await writer.ExecuteAsync(writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id), new DynamoUpdate()
                .Set("status", new(JobStatuses.Building))
                .Set("leaseOwner", new(leaseOwner))
                .Set("leaseToken", new(leaseToken))
                .Set("leaseUntil", Number(leaseUntil.ToUnixTimeMilliseconds()))
                .Set("expectedRevision", Number(expectedRevision))
                .Set("updatedAt", Iso(now))
                .Set(DynamoKeys.Gsi2Pk, new(JobWorkPrefix + JobStatuses.Building))
                .Set(DynamoKeys.Gsi2Sk, new($"{Iso(now).S}#{job.Id:D}"))
                .Add("attempt", Number(1)),
                condition: Claimable(now, "#att < :max", maxAttempts)), ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// A claimable job that already used every attempt → FAILED <c>attempts_exhausted</c> and the lock released,
    /// guarded by the claim condition. False if the condition failed.
    /// </summary>
    public async Task<bool> TryFailExhaustedAsync(PublishJob job, DateTimeOffset now, int maxAttempts, CancellationToken ct)
    {
        try
        {
            await writer.TransactAsync(
            [
                writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id),
                    Terminal(JobStatuses.Failed, [new(PublishErrorCodes.AttemptsExhausted, "Publishing failed after several attempts. Please try again.")], now),
                    condition: Claimable(now, "#att >= :max", maxAttempts)),
                ReleaseLock(job),
            ], cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (TransactionCanceledException)
        {
            return false;
        }
    }

    /// <summary>Heartbeat: extends the lease only while this claim still holds it (<c>leaseToken = :mine AND leaseUntil &gt; :now</c>).</summary>
    public Task RenewLeaseAsync(PublishJob job, string leaseToken, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct) =>
        writer.ExecuteAsync(writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id), new DynamoUpdate()
            .Set("leaseUntil", Number(leaseUntil.ToUnixTimeMilliseconds()))
            .Set("updatedAt", Iso(now)),
            condition: Mine(leaseToken, now)), ct);

    /// <summary>Gives the lease back after a transient failure, so the retry can claim at once (only while still mine).</summary>
    public async Task ReleaseLeaseAsync(PublishJob job, string leaseToken, CancellationToken ct)
    {
        try
        {
            await writer.ExecuteAsync(writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id), new DynamoUpdate()
                .Set("leaseUntil", Number(0)),
                condition: Mine(leaseToken)), ct).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            // Taken over or finished meanwhile: nothing to give back.
        }
    }

    /// <summary>D5-2: the header's <c>changeSeq</c> of this build attempt, stored before any catalog read.</summary>
    public Task SetSourceChangeSeqAsync(PublishJob job, string leaseToken, long sourceChangeSeq, DateTimeOffset now, CancellationToken ct) =>
        writer.ExecuteAsync(writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id), new DynamoUpdate()
            .Set("sourceChangeSeq", Number(sourceChangeSeq))
            .Set("updatedAt", Iso(now)),
            condition: Mine(leaseToken, now)), ct);

    /// <summary>The job ends (SUPERSEDED or FAILED) and the lock is released, only while this claim holds it.</summary>
    public Task FinishAsync(PublishJob job, string leaseToken, string status, IReadOnlyList<PublishError> errors, DateTimeOffset now, CancellationToken ct) =>
        writer.TransactAsync(
        [
            writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id), Terminal(status, errors, now), condition: Mine(leaseToken)),
            ReleaseLock(job),
        ], cancellationToken: ct);

    /// <summary>
    /// UNCHANGED (D5-10): job → UNCHANGED, lock released, <c>MenuPublishUnchanged</c> in the outbox, and a
    /// <c>ConditionCheck</c> that <c>CURRENT.pointerRevision</c> is still the compared one. No new version.
    /// </summary>
    public Task CompleteUnchangedAsync(PublishJob job, string leaseToken, PublicationPointer current, long sourceChangeSeq, DateTimeOffset now, CancellationToken ct) =>
        writer.TransactAsync(
        [
            writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id), Terminal(JobStatuses.Unchanged, [], now)
                .Set("publishNumber", Number(current.PublishNumber)), condition: Mine(leaseToken)),
            ReleaseLock(job),
            DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(QueueNames.Events, PublishingEvents.MenuPublishUnchanged, TenantId,
                new MenuPublishUnchangedEvent(job.MenuId, job.Id, current.PublishNumber, current.PointerRevision, sourceChangeSeq))),
            writer.ConditionCheck(PublishingTable.Name, CurrentKey(job.MenuId), new DynamoCondition(
                "#rev = :rev",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["#rev"] = "pointerRevision" },
                new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":rev"] = Number(current.PointerRevision) })),
        ], cancellationToken: ct);

    /// <summary>
    /// The commit transaction (P9), executed by the caller inside the tenant fence: <c>CURRENT</c> (created when
    /// <paramref name="expectedRevision"/> is 0, else conditional on it), <c>VER#n</c> (new), <c>PUB#</c> per
    /// location (new, kept, removed), job → COMMITTED (<c>status = BUILDING AND leaseToken = :mine</c>),
    /// <c>ACTIVEJOB</c> deleted (<c>jobId = :job</c>), <c>MenuPublicationCommitted</c> in the outbox.
    /// </summary>
    public IReadOnlyList<DynamoWrite> CommitWrites(PublishJob job, string leaseToken, PublishCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        var pointer = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["status"] = new(PointerStatuses.Live),
            ["publishNumber"] = Number(commit.PublishNumber),
            ["pointerRevision"] = Number(commit.ExpectedRevision + 1),
            ["snapshotKey"] = new(commit.SnapshotKey),
            ["checksum"] = new(commit.Checksum),
            ["sourceDraftVersion"] = Number(job.DraftVersion!.Value),
            ["sourceChangeSeq"] = Number(commit.SourceChangeSeq),
            ["liveDraftVersion"] = Number(job.DraftVersion!.Value),
            ["locationIds"] = GuidList(commit.LocationIds),
            ["publishedAt"] = Iso(commit.Now),
            ["publishedBy"] = new(job.RequestedBy.ToString("D")),
            ["jobId"] = new(job.Id.ToString("D")),
        };
        if (commit.Schedule is not null)
        {
            pointer["schedule"] = new(commit.Schedule);
        }

        var writes = new List<DynamoWrite>();
        if (commit.ExpectedRevision == 0)
        {
            pointer["entity"] = new("CURRENT");
            pointer["menuId"] = new(job.MenuId.ToString("D"));
            writes.Add(writer.Create(PublishingTable.Name, CurrentKey(job.MenuId), pointer));
        }
        else
        {
            var update = new DynamoUpdate();
            foreach (var (name, value) in pointer)
            {
                update.Set(name, value);
            }

            if (commit.Schedule is null)
            {
                update.Remove("schedule");
            }

            writes.Add(writer.Update(PublishingTable.Name, CurrentKey(job.MenuId), update, condition: new DynamoCondition(
                "#rev = :expected",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["#rev"] = "pointerRevision" },
                new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":expected"] = Number(commit.ExpectedRevision) })));
        }

        var version = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("VER"),
            ["publishNumber"] = Number(commit.PublishNumber),
            ["snapshotKey"] = new(commit.SnapshotKey),
            ["checksum"] = new(commit.Checksum),
            ["sourceDraftVersion"] = Number(job.DraftVersion!.Value),
            ["sourceChangeSeq"] = Number(commit.SourceChangeSeq),
            ["locationIds"] = GuidList(commit.LocationIds),
            ["itemCount"] = Number(commit.ItemCount),
            ["publishedAt"] = Iso(commit.Now),
            ["publishedBy"] = new(job.RequestedBy.ToString("D")),
            ["jobId"] = new(job.Id.ToString("D")),
        };
        if (commit.Schedule is not null)
        {
            version["schedule"] = new(commit.Schedule);
        }

        writes.Add(writer.Create(PublishingTable.Name, VersionKey(job.MenuId, commit.PublishNumber), version));

        var index = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["publishNumber"] = Number(commit.PublishNumber),
            ["pointerRevision"] = Number(commit.ExpectedRevision + 1),
        };
        foreach (var location in commit.LocationIds.Distinct())
        {
            if (commit.PreviousLocationIds.Contains(location))
            {
                var update = new DynamoUpdate();
                foreach (var (name, value) in index)
                {
                    update.Set(name, value);
                }

                writes.Add(writer.Update(PublishingTable.Name, PubKey(location, job.MenuId), update));
            }
            else
            {
                writes.Add(writer.Create(PublishingTable.Name, PubKey(location, job.MenuId), new Dictionary<string, AttributeValue>(index, StringComparer.Ordinal)
                {
                    ["entity"] = new("PUB"),
                    ["menuId"] = new(job.MenuId.ToString("D")),
                    ["locationId"] = new(location.ToString("D")),
                }));
            }
        }

        foreach (var removed in commit.PreviousLocationIds.Except(commit.LocationIds))
        {
            writes.Add(writer.Delete(PublishingTable.Name, PubKey(removed, job.MenuId)));
        }

        writes.Add(writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id), Terminal(JobStatuses.Committed, [], commit.Now, keepWorkFor: job.Id)
            .Set("publishNumber", Number(commit.PublishNumber))
            .Set("affectedLocations", GuidList(commit.LocationIds.Union(commit.PreviousLocationIds))),
            condition: Mine(leaseToken, status: JobStatuses.Building)));
        writes.Add(ReleaseLock(job));
        writes.Add(DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(QueueNames.Events, PublishingEvents.MenuPublicationCommitted, TenantId,
            new MenuPublicationCommittedEvent(job.MenuId, job.Id, PublicationTypes.Publish, commit.PublishNumber, commit.ExpectedRevision + 1, commit.SourceChangeSeq))));
        return writes;
    }

    /// <summary>Items of <see cref="CommitWrites"/> besides the <c>PUB#</c> ones.</summary>
    public const int CommitFixedItems = 5;

    /// <summary>
    /// After a commit whose lock was lost and whose status re-check couldn't be written: marks the committed job and
    /// enqueues a new job message in one transaction (doc 04 §4.1 takedown step 6). The new message has its own receive
    /// count, so the re-check is retried even when the commit happened on the job's last attempt. Only while this
    /// claim's token is on the job.
    /// </summary>
    public Task RequestRecheckRetryAsync(PublishJob job, string leaseToken, CancellationToken ct) =>
        writer.TransactAsync(
        [
            writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id),
                new DynamoUpdate().Set("recheckPending", new AttributeValue { BOOL = true }),
                condition: Mine(leaseToken, status: JobStatuses.Committed)),
            DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(
                QueueNames.Publishing, MessagePublishJobRequested, TenantId, new PublishJobRequestedMessage(job.MenuId, job.Id))),
        ], cancellationToken: ct);

    /// <summary>The pending re-check was written: removes the mark (only while the claim's token is on the job).</summary>
    public Task ClearRecheckPendingAsync(PublishJob job, string leaseToken, CancellationToken ct) =>
        writer.ExecuteAsync(writer.Update(PublishingTable.Name, JobKey(job.MenuId, job.Id),
            new DynamoUpdate().Remove("recheckPending"),
            condition: Mine(leaseToken, status: JobStatuses.Committed)), ct);

    public async Task<bool> IsRecheckPendingAsync(PublishJob job, CancellationToken ct) =>
        await GetAsync(JobKey(job.MenuId, job.Id), ct).ConfigureAwait(false) is { } item
        && item.TryGetValue("recheckPending", out var pending) && pending.BOOL == true;

    // ---------------------------------------------------------------- manifests (P10; takedown D5-13 steps 2 and 5)

    /// <summary>The location's <c>MANIFEST</c> state, or null if it was never marked.</summary>
    public async Task<ManifestState?> GetManifestAsync(Guid locationId, CancellationToken ct) =>
        await GetAsync(ManifestKey(locationId), ct).ConfigureAwait(false) is { } item
            ? new ManifestState(
                locationId, Long(item["dirtyVersion"]), OptionalLong(item, "builtVersion"), OptionalLong(item, "builtStatusVersion"),
                item.TryGetValue("dirty", out var dirty) && dirty.BOOL == true)
            : null;

    /// <summary>
    /// P10 mark: <c>ADD dirtyVersion 1, SET dirty = true</c> and the WorkIndex attributes (an intended upsert:
    /// the first marking creates the item), with a <c>ManifestDirty</c> job message, in one transaction.
    /// </summary>
    public Task MarkManifestDirtyAsync(Guid locationId, string reason, DateTimeOffset now, CancellationToken ct) =>
        writer.TransactAsync(
        [
            writer.UpsertUpdate(PublishingTable.Name, ManifestKey(locationId), new DynamoUpdate()
                .Add("dirtyVersion", Number(1))
                .Set("entity", new("MANIFEST"))
                .Set("locationId", new(locationId.ToString("D")))
                .Set("dirty", new AttributeValue { BOOL = true })
                .Set("lastMarkReason", new(reason))
                .Set(DynamoKeys.Gsi2Pk, new(ManifestWorkPartition))
                .Set(DynamoKeys.Gsi2Sk, new($"{Iso(now).S}#{locationId:D}")), IntentionalUpsert.Manifest),
            DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(
                QueueNames.Publishing, MessageManifestDirty, TenantId, new ManifestDirtyMessage(locationId))),
        ], cancellationToken: ct);

    /// <summary>Message type of the manifest job message on the <c>publishing</c> queue (handled by the builder, slice 5d).</summary>
    public const string MessageManifestDirty = "publishing.manifest_dirty";

    private const string ManifestWorkPartition = "WORK#MANIFEST";

    // ---------------------------------------------------------------- conditions and updates

    /// <summary>REQUESTED, or BUILDING with an expired lease, with an extra attempt condition.</summary>
    private static DynamoCondition Claimable(DateTimeOffset now, string attempts, int maxAttempts) => new(
        $"(#st = :req OR (#st = :bld AND #lu < :now)) AND {attempts}",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["#st"] = "status", ["#lu"] = "leaseUntil", ["#att"] = "attempt" },
        new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            [":req"] = new(JobStatuses.Requested),
            [":bld"] = new(JobStatuses.Building),
            [":now"] = Number(now.ToUnixTimeMilliseconds()),
            [":max"] = Number(maxAttempts),
        });

    /// <summary>
    /// D5-18: this claim still owns the job — <c>leaseToken = :mine</c> and BUILDING (and, for renewals and
    /// progress writes, an unexpired lease).
    /// </summary>
    private static DynamoCondition Mine(string leaseToken, DateTimeOffset? now = null, string status = JobStatuses.Building)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal) { ["#tok"] = "leaseToken", ["#st"] = "status" };
        var values = new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":mine"] = new(leaseToken), [":bld"] = new(status) };
        var expression = "#tok = :mine AND #st = :bld";
        if (now is { } at)
        {
            names["#lu"] = "leaseUntil";
            values[":now"] = Number(at.ToUnixTimeMilliseconds());
            expression += " AND #lu > :now";
        }

        return new DynamoCondition(expression, names, values);
    }

    /// <summary>A terminal status (or COMMITTED, which keeps the WorkIndex entry until LIVE in slice 5d).</summary>
    private static DynamoUpdate Terminal(string status, IReadOnlyList<PublishError> errors, DateTimeOffset now, Guid? keepWorkFor = null)
    {
        var update = new DynamoUpdate()
            .Set("status", new(status))
            .Set("updatedAt", Iso(now));
        if (errors.Count > 0)
        {
            update.Set("errors", new(JsonSerializer.Serialize(errors, Json)));
        }

        if (keepWorkFor is Guid jobId)
        {
            update.Set(DynamoKeys.Gsi2Pk, new(JobWorkPrefix + status)).Set(DynamoKeys.Gsi2Sk, new($"{Iso(now).S}#{jobId:D}"));
        }
        else
        {
            update.Remove(DynamoKeys.Gsi2Pk).Remove(DynamoKeys.Gsi2Sk).Set("ttl", Number((now + JobRetention).ToUnixTimeSeconds()));
        }

        return update;
    }

    /// <summary>Terminal jobs are removed by TTL 90 days after they ended (doc 07 §3.3).</summary>
    private static readonly TimeSpan JobRetention = TimeSpan.FromDays(90);

    private DynamoWrite ReleaseLock(PublishJob job) =>
        writer.Delete(PublishingTable.Name, ActiveJobKey(job.MenuId), new DynamoCondition(
            "#job = :job",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["#job"] = "jobId" },
            new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":job"] = new(job.Id.ToString("D")) }));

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
