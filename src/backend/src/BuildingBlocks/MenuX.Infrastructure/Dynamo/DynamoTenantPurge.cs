using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MenuX.Infrastructure.Dynamo;

/// <summary>
/// Tenant purge for one module table (doc 07 §7.3 step 4; ADR-09, TI-3, TI-9): each pass reads up to
/// <see cref="PageSize"/> keys of the tenant from the keys-only <c>TenantIndex</c> and deletes them with
/// <see cref="DynamoItemWriter.DeleteBatchAsync"/>. The deletion handler calls it until a pass deletes
/// nothing, so index lag only costs an extra pass. Writes no outbox records (TI-5).
/// The purge runs in its own scope with the tenant context of the tenant being deleted (no user), so the
/// writer's tenant checks apply to purges as well.
/// <paramref name="deleteLast"/>: an item kept until everything else of the tenant in the table is gone
/// (e.g. Publishing's <c>TENANTGUARD</c>, doc 07 §3.3), then deleted in a pass of its own.
/// </summary>
public sealed class DynamoTenantPurge(string moduleKey, string table, IServiceScopeFactory scopes, Func<Guid, DynamoItemKey>? deleteLast = null) : ITenantDataPurge
{
    public const int PageSize = 500;

    public string ModuleKey => moduleKey;

    public Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken) =>
        PurgeTableOnceAsync(scopes, table, tenantId, cancellationToken, deleteLast?.Invoke(tenantId));

    /// <summary>
    /// One purge pass over a module table for <paramref name="tenantId"/>: up to <see cref="PageSize"/> keys
    /// from TenantIndex, deleted through the writer in a scope with that tenant's context. Returns the number
    /// deleted (0 = nothing left that the index shows). Modules with extra stores (e.g. S3) compose this.
    /// </summary>
    public static async Task<long> PurgeTableOnceAsync(
        IServiceScopeFactory scopes, string table, Guid tenantId, CancellationToken cancellationToken, DynamoItemKey? deleteLast = null)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;
            services.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenantId, null));
            var dynamo = services.GetRequiredService<IAmazonDynamoDB>();
            var tableName = services.GetRequiredService<IOptions<DynamoOptions>>().Value
                .TableName(services.GetRequiredService<DynamoTableRegistry>().Get(table).Name);

            var keys = new List<DynamoItemKey>();
            var lastSeen = false;
            Dictionary<string, AttributeValue>? start = null;
            do
            {
                var page = await dynamo.QueryAsync(new QueryRequest
                {
                    TableName = tableName,
                    IndexName = DynamoKeys.TenantIndex,
                    KeyConditionExpression = "#t = :t",
                    ExpressionAttributeNames = new Dictionary<string, string> { ["#t"] = DynamoKeys.TenantPk },
                    ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = new(DynamoKeys.TenantPartition(tenantId)) },
                    ExclusiveStartKey = start,
                    Limit = PageSize - keys.Count,
                }, cancellationToken).ConfigureAwait(false);
                foreach (var key in (page.Items ?? []).Select(i => new DynamoItemKey(i[DynamoKeys.Pk].S, i[DynamoKeys.Sk].S)))
                {
                    if (key == deleteLast)
                    {
                        lastSeen = true;
                    }
                    else
                    {
                        keys.Add(key);
                    }
                }

                start = page.LastEvaluatedKey is { Count: > 0 } last ? last : null;
            }
            while (start is not null && keys.Count < PageSize);

            if (keys.Count == 0 && lastSeen)
            {
                keys.Add(deleteLast!); // everything else is gone: now the deferred item
            }

            return keys.Count == 0
                ? 0
                : await services.GetRequiredService<DynamoItemWriter>().DeleteBatchAsync(table, keys, cancellationToken).ConfigureAwait(false);
        }
    }
}
