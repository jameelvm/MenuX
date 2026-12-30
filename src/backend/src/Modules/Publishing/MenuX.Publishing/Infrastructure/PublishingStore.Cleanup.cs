using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Publishing.Domain;

namespace MenuX.Publishing.Infrastructure;

/// <summary>The cleanup message on the <c>publishing</c> queue. No age in it: the handler reads the settings of that moment.</summary>
public sealed record VersionCleanupMessage(Guid MenuId);

/// <summary>Cleanup of old versions (slice 8e-7; D5-5, D8-10). A version's item always stays; only its file goes.</summary>
public sealed partial class PublishingStore
{
    public const string MessageVersionCleanup = "publishing.version_cleanup";

    /// <summary>Versions per transaction, with room for the two checks.</summary>
    private const int CleanupBatch = 50;

    /// <summary>A repeated cleanup continues with its own lock only while the reconciler can't be releasing it.</summary>
    private static readonly TimeSpan CleanupLockLife = TimeSpan.FromMinutes(10);

    public async Task<IReadOnlyList<PublishedVersion>> ListAllVersionsAsync(Guid menuId, CancellationToken ct)
    {
        var versions = new List<PublishedVersion>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = TableName,
                KeyConditionExpression = "#pk = :pk AND begins_with(#sk, :ver)",
                ExpressionAttributeNames = new() { ["#pk"] = DynamoKeys.Pk, ["#sk"] = DynamoKeys.Sk },
                ExpressionAttributeValues = new() { [":pk"] = new(MenuPartition(menuId)), [":ver"] = new(VersionPrefix + "#") },
                ConsistentRead = true,
                ExclusiveStartKey = start,
            }, ct).ConfigureAwait(false);
            versions.AddRange((page.Items ?? []).Select(ToVersion));
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);

        return versions;
    }

    public Task RequestCleanupAsync(Guid menuId, CancellationToken ct) =>
        writer.ExecuteAsync(DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(
            QueueNames.Publishing, MessageVersionCleanup, TenantId, new VersionCleanupMessage(menuId))), ct);

    /// <summary>
    /// Marks versions as cleaned up: from now on they can't be restored. Only while <c>CURRENT</c> is what the caller saw and
    /// no job runs for the menu, so a restore that started first wins. False: nothing of that batch was marked.
    /// </summary>
    public async Task<bool> TryMarkPurgedAsync(Guid menuId, IEnumerable<long> publishNumbers, long pointerRevision, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var batch in publishNumbers.Chunk(CleanupBatch))
        {
            try
            {
                await writer.TransactAsync(
                [
                    writer.ConditionCheck(PublishingTable.Name, CurrentKey(menuId), AtRevision(pointerRevision)),
                    writer.ConditionCheck(PublishingTable.Name, ActiveJobKey(menuId), new DynamoCondition(
                        "attribute_not_exists(#pk)", new Dictionary<string, string>(StringComparer.Ordinal) { ["#pk"] = DynamoKeys.Pk })),
                    .. batch.Select(n => writer.Update(PublishingTable.Name, VersionKey(menuId, n),
                        new DynamoUpdate().Set("snapshotPurged", new AttributeValue { BOOL = true }).Set("purgedAt", Iso(now)),
                        condition: new DynamoCondition(
                            "attribute_not_exists(#at)", new Dictionary<string, string>(StringComparer.Ordinal) { ["#at"] = "purgedAt" }))),
                ], cancellationToken: ct).ConfigureAwait(false);
            }
            catch (TransactionCanceledException)
            {
                return false; // the next daily pass looks again
            }
        }

        return true;
    }

    /// <summary>
    /// The menu's lock (<c>ACTIVEJOB</c>, type <see cref="JobTypes.Cleanup"/>) for the moment in which files are deleted: a
    /// publish finds an identical file "already stored", so it must not run at the same time. <paramref name="lockId"/> is the
    /// message ID, so a repeated message continues after a crash; the reconciler releases what is left behind.
    /// </summary>
    public async Task<bool> TryLockForCleanupAsync(Guid menuId, Guid lockId, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            await writer.ExecuteAsync(writer.Create(PublishingTable.Name, ActiveJobKey(menuId), new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
            {
                ["entity"] = new("ACTIVEJOB"),
                ["jobId"] = new(lockId.ToString("D")),
                ["type"] = new(JobTypes.Cleanup),
                ["createdAt"] = Iso(now),
                [DynamoKeys.Gsi2Pk] = new(ActiveJobWorkPartition),
                [DynamoKeys.Gsi2Sk] = new($"{Iso(now).S}#{menuId:D}"),
            }), ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return await GetAsync(ActiveJobKey(menuId), ct).ConfigureAwait(false) is { } held
                && held["jobId"].S == lockId.ToString("D")
                && DateTimeOffset.Parse(held["createdAt"].S, System.Globalization.CultureInfo.InvariantCulture) > now - CleanupLockLife;
        }
    }

    /// <summary>The files are gone: remembered on the versions, so no later pass looks for them.</summary>
    public async Task MarkSnapshotsRemovedAsync(Guid menuId, IEnumerable<long> publishNumbers, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var number in publishNumbers)
        {
            await writer.ExecuteAsync(writer.Update(PublishingTable.Name, VersionKey(menuId, number),
                new DynamoUpdate().Set("snapshotRemovedAt", Iso(now))), ct).ConfigureAwait(false);
        }
    }
}
