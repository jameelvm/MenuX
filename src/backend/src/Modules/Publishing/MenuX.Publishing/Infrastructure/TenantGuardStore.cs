using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Tenancy;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Infrastructure;

/// <summary>The stored <c>TENANTGUARD</c>: <c>ACTIVE</c> or <c>BLOCKED</c>, and the PostgreSQL <c>status_version</c> it reflects.</summary>
public sealed record TenantGuard(string Status, long StatusVersion, string TenantStatus);

/// <summary>
/// <c>TENANTGUARD</c> (doc 07 §3.3; D5-7): a DynamoDB projection of <c>tenancy.tenants.status</c> that the
/// publish commit checks inside its transaction. It is <b>never the only proof</b> that a tenant is active:
/// the commit also runs inside <see cref="ITenancyApi.RunWhileTenantActiveAsync{T}"/>.
/// <list type="bullet">
/// <item>Only newer <c>statusVersion</c>s are applied, so old, duplicate and out-of-order events change nothing.</item>
/// <item>Writes are the F5 intentional upsert (<see cref="IntentionalUpsert.TenantGuard"/>), except for a
/// tenant that is being deleted: then the guard is only updated if it still exists, so a late event never
/// recreates it after the purge (which deletes it last).</item>
/// </list>
/// </summary>
public sealed class TenantGuardStore(IAmazonDynamoDB dynamo, DynamoItemWriter writer, IOptions<DynamoOptions> options, ITenantContext tenant)
{
    public const string Sk = "TENANTGUARD";
    public const string Active = "ACTIVE";
    public const string Blocked = "BLOCKED";

    private const string StatusAttribute = "status";
    private const string VersionAttribute = "statusVersion";
    private const string TenantStatusAttribute = "tenantStatus";

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Tenant guard access needs a tenant context.");

    public static DynamoItemKey KeyFor(Guid tenantId) => new(DynamoKeys.TenantPartition(tenantId), Sk);

    public async Task<TenantGuard?> GetAsync(CancellationToken cancellationToken = default)
    {
        var key = KeyFor(TenantId);
        var response = await dynamo.GetItemAsync(new GetItemRequest
        {
            TableName = options.Value.TableName(PublishingTable.Name),
            Key = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
            {
                [DynamoKeys.Pk] = new(key.Pk),
                [DynamoKeys.Sk] = new(key.Sk),
            },
            ConsistentRead = true,
        }, cancellationToken).ConfigureAwait(false);
        return response.Item is { Count: > 0 } item
            ? new TenantGuard(
                item[StatusAttribute].S,
                long.Parse(item[VersionAttribute].N, CultureInfo.InvariantCulture),
                item.TryGetValue(TenantStatusAttribute, out var raw) ? raw.S : string.Empty)
            : null;
    }

    /// <summary>
    /// Applies <paramref name="status"/> if it is newer than the stored guard. Returns false when nothing
    /// changed (same or older version, or a deleted tenant's guard that no longer exists).
    /// </summary>
    public async Task<bool> ApplyAsync(TenantStatusSnapshot status, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (status.TenantId != TenantId)
        {
            throw new InvalidOperationException("The status belongs to another tenant than the current context.");
        }

        var update = new DynamoUpdate()
            .Set(StatusAttribute, new AttributeValue(status.IsActive ? Active : Blocked))
            .Set(VersionAttribute, new AttributeValue { N = status.StatusVersion.ToString(CultureInfo.InvariantCulture) })
            .Set(TenantStatusAttribute, new AttributeValue(status.Status))
            .Set("updatedAt", new AttributeValue(DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)));
        var key = KeyFor(TenantId);
        var beingDeleted = status.Status is TenantStatuses.Deleting or TenantStatuses.Deleted;
        var write = beingDeleted
            ? writer.Update(PublishingTable.Name, key, update, condition: Newer(status.StatusVersion, allowMissing: false))
            : writer.UpsertUpdate(PublishingTable.Name, key, update, IntentionalUpsert.TenantGuard, Newer(status.StatusVersion, allowMissing: true));
        try
        {
            await writer.ExecuteAsync(write, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The commit's guard check (doc 07 §3.3 P9): <c>status = ACTIVE AND statusVersion = :v</c>, where
    /// <c>:v</c> is the version read under the share lock. Refresh the guard with <see cref="ApplyAsync"/>
    /// from that read first, so a missing or older guard doesn't fail the commit.
    /// </summary>
    public DynamoWrite ActiveCheck(TenantStatusSnapshot status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return writer.ConditionCheck(PublishingTable.Name, KeyFor(TenantId), new DynamoCondition(
            "#g_status = :g_active AND #g_ver = :g_ver",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["#g_status"] = StatusAttribute, ["#g_ver"] = VersionAttribute },
            new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
            {
                [":g_active"] = new(Active),
                [":g_ver"] = new() { N = status.StatusVersion.ToString(CultureInfo.InvariantCulture) },
            }));
    }

    private static DynamoCondition Newer(long version, bool allowMissing) => new(
        allowMissing ? "attribute_not_exists(#g_ver) OR #g_ver < :g_ver" : "#g_ver < :g_ver",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["#g_ver"] = VersionAttribute },
        new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            [":g_ver"] = new() { N = version.ToString(CultureInfo.InvariantCulture) },
        });
}
