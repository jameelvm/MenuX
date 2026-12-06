using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.IntegrationTests.Dynamo;
using MenuX.Media.Infrastructure;

namespace MenuX.IntegrationTests.Media;

/// <summary>
/// Looks at one tenant's media outbox items. Other tests share the DynamoDB Local table and the SQS
/// queues, so relay and drain counts are global; assertions about "this upload's job" check these
/// items instead of counting messages.
/// </summary>
internal static class MediaOutboxProbe
{
    public static async Task<List<DynamoItemKey>> OutboxItemsAsync(Guid tenant)
    {
        var response = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
        {
            TableName = DynamoDbFixture.Table(MediaTable.Name),
            KeyConditionExpression = "PK = :p",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":p"] = new($"{DynamoKeys.TenantPartition(tenant)}#OUTBOX") },
            ConsistentRead = true,
        }, TestContext.Current.CancellationToken);
        return [.. response.Items.Select(i => new DynamoItemKey(i["PK"].S, i["SK"].S))];
    }

    public static async Task<bool> IsUnsentAsync(DynamoItemKey key)
    {
        var item = await DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = DynamoDbFixture.Table(MediaTable.Name),
            Key = new Dictionary<string, AttributeValue> { ["PK"] = new(key.Pk), ["SK"] = new(key.Sk) },
            ConsistentRead = true,
        }, TestContext.Current.CancellationToken);
        return item.Item.ContainsKey(DynamoKeys.Gsi2Pk) && !item.Item.ContainsKey("sentAt");
    }

    /// <summary>Puts a sent outbox item back into the WorkIndex, as if the relay crashed before marking it sent.</summary>
    public static async Task RearmAsync(Guid tenant, DynamoItemKey key)
    {
        await using var services = DynamoDbFixture.Current.Services();
        var writer = DynamoDbFixture.WriterFor(services, tenant);
        await writer.ExecuteAsync(writer.Update(MediaTable.Name, key, new DynamoUpdate()
            .Set(DynamoKeys.Gsi2Pk, new AttributeValue(DynamoOutbox.WorkPartition))
            .Set(DynamoKeys.Gsi2Sk, new AttributeValue($"{DateTimeOffset.UtcNow:O}#rearmed"))
            .Remove("sentAt").Remove("ttl")), TestContext.Current.CancellationToken);
    }

    /// <summary>True when the tenant has outbox items and every one is marked sent.</summary>
    public static async Task<bool> AllSentAsync(Guid tenant)
    {
        var keys = await OutboxItemsAsync(tenant);
        foreach (var key in keys)
        {
            if (await IsUnsentAsync(key))
            {
                return false;
            }
        }

        return keys.Count > 0;
    }
}
