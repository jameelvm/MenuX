using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Infrastructure;

/// <summary>A QR or route item waiting for its public file: its tenant (from the WorkIndex sort key) and its key.</summary>
public sealed record ProjectionWorkEntry(Guid TenantId, DynamoItemKey Key);

/// <summary>An item the WorkIndex lists: its tenant and the entity ID in its partition key (menu or location), and its sort key.</summary>
public sealed record WorkEntry(Guid TenantId, Guid PartitionId, string SortKey);

/// <summary>
/// The reconciler's reads of the Publishing table's sparse, keys-only WorkIndex (doc 07; principle 13): items that
/// waited longer than they should, across every tenant. Read-only; every repair then goes through a
/// <see cref="PublishingStore"/> scoped to the item's tenant, with its own conditions.
/// </summary>
public sealed class PublishingWorkIndex(IAmazonDynamoDB dynamo, IOptions<DynamoOptions> options)
{
    /// <summary>Entries of <paramref name="partition"/> whose time (the start of <c>GSI2SK</c>) is before <paramref name="before"/>.</summary>
    public async Task<IReadOnlyList<WorkEntry>> ListOlderThanAsync(string partition, DateTimeOffset before, CancellationToken ct)
    {
        var entries = new List<WorkEntry>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = options.Value.TableName(PublishingTable.Name),
                IndexName = DynamoKeys.WorkIndex,
                KeyConditionExpression = "#p = :p AND #s < :before",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#p"] = DynamoKeys.Gsi2Pk, ["#s"] = DynamoKeys.Gsi2Sk },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    [":p"] = new(partition),
                    [":before"] = new(before.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)), // the store's format
                },
                ExclusiveStartKey = start,
            }, ct).ConfigureAwait(false);
            foreach (var item in page.Items ?? [])
            {
                if (Parse(item[DynamoKeys.Pk].S) is var (tenant, id))
                {
                    entries.Add(new WorkEntry(tenant, id, item[DynamoKeys.Sk].S));
                }
            }

            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);

        return entries;
    }

    /// <summary>Whether a publish, rollback or unpublish of the tenant holds a menu lock (<c>ACTIVEJOB</c>).</summary>
    public async Task<bool> HasActiveJobAsync(Guid tenantId, DateTimeOffset now, CancellationToken ct) =>
        (await ListOlderThanAsync(PublishingStore.ActiveJobWorkPartition, now + TimeSpan.FromHours(1), ct).ConfigureAwait(false)).Any(e => e.TenantId == tenantId);

    /// <summary>
    /// QR and route items pending in <c>WORK#PROJ</c> since before <paramref name="before"/> (slice 6e). Their partition
    /// key is global, so the tenant comes from the sort key <c>{time}#{tenantId}</c>.
    /// </summary>
    public async Task<IReadOnlyList<ProjectionWorkEntry>> ListProjectionsOlderThanAsync(DateTimeOffset before, CancellationToken ct)
    {
        var entries = new List<ProjectionWorkEntry>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = options.Value.TableName(PublishingTable.Name),
                IndexName = DynamoKeys.WorkIndex,
                KeyConditionExpression = "#p = :p AND #s < :before",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#p"] = DynamoKeys.Gsi2Pk, ["#s"] = DynamoKeys.Gsi2Sk },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    [":p"] = new(PublishingStore.ProjectionWorkPartition),
                    [":before"] = new(before.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
                },
                ExclusiveStartKey = start,
            }, ct).ConfigureAwait(false);
            foreach (var item in page.Items ?? [])
            {
                var sortKey = item[DynamoKeys.Gsi2Sk].S;
                var hash = sortKey.LastIndexOf('#');
                if (hash > 0 && Guid.TryParse(sortKey.AsSpan(hash + 1), CultureInfo.InvariantCulture, out var tenant))
                {
                    entries.Add(new ProjectionWorkEntry(tenant, new DynamoItemKey(item[DynamoKeys.Pk].S, item[DynamoKeys.Sk].S)));
                }
            }

            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);

        return entries;
    }

    /// <summary><c>T#{tenant}#M#{menu}</c> or <c>T#{tenant}#L#{location}</c>; null for anything else.</summary>
    private static (Guid Tenant, Guid Id)? Parse(string pk)
    {
        var parts = pk.Split('#');
        return parts.Length == 4 && parts[0] == "T" && parts[2] is "M" or "L"
            && Guid.TryParse(parts[1], CultureInfo.InvariantCulture, out var tenant) && Guid.TryParse(parts[3], CultureInfo.InvariantCulture, out var id)
            ? (tenant, id)
            : null;
    }
}
