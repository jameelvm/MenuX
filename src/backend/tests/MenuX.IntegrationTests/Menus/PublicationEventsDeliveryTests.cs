using System.Globalization;
using System.Net;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Amazon.SQS.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.IntegrationTests.Worker;
using MenuX.Menus.Infrastructure;
using MenuX.Publishing.Contracts;

namespace MenuX.IntegrationTests.Menus;

/// <summary>
/// The worker consumes both publication events from the SQS <c>events</c> queue (D5-2, D5-10, D5-15): the
/// registrations exist and the handler runs with the message's tenant. The rules themselves are in
/// <see cref="MenuChangeSeqTests"/>.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class PublicationEventsDeliveryTests(PostgresFixture db, LocalStackFixture localStack) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ApiFactory _api = new(db);

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task The_worker_applies_publish_unchanged_and_rollback_events_from_the_queue()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var owner = await _api.SignInAsync("publication-delivery");
        var tenant = await owner.CreateTenantAsync();
        var item = await owner.CreateCatalogItemAsync(tenant);
        var menu = await MenuChangeRoutes.BuildAsync(owner, tenant, item, item, []);
        var seq = long.Parse((await HeaderAsync(tenant, menu.Id))["changeSeq"].N, CultureInfo.InvariantCulture);

        await SendAsync(worker, tenant, PublishingEvents.MenuPublicationCommitted,
            new MenuPublicationCommittedEvent(menu.Id, Guid.CreateVersion7(), PublicationTypes.Publish, 1, 1, seq));
        await worker.DrainAsync(QueueNames.Events, maxPolls: 100);
        Assert.False((await HeaderAsync(tenant, menu.Id))["hasUnpublishedChanges"].BOOL);

        await SendAsync(worker, tenant, PublishingEvents.MenuPublicationCommitted,
            new MenuPublicationCommittedEvent(menu.Id, Guid.CreateVersion7(), PublicationTypes.Rollback, 1, 2, null));
        await worker.DrainAsync(QueueNames.Events, maxPolls: 100);
        Assert.True((await HeaderAsync(tenant, menu.Id))["hasUnpublishedChanges"].BOOL);

        await SendAsync(worker, tenant, PublishingEvents.MenuPublishUnchanged,
            new MenuPublishUnchangedEvent(menu.Id, Guid.CreateVersion7(), 1, 2, seq));
        await worker.DrainAsync(QueueNames.Events, maxPolls: 100);
        var header = await HeaderAsync(tenant, menu.Id);
        Assert.False(header["hasUnpublishedChanges"].BOOL);
        Assert.Equal("2", header["publicationRevision"].N);
        Assert.Equal(0, (await worker.CountAsync(await worker.DeadLetterUrlAsync(QueueNames.Events))).Visible);
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Get, $"/api/menus/{menu.Id}", tenant)).StatusCode);
    }

    private static async Task SendAsync(WorkerHarness worker, Guid tenant, string type, object payload) =>
        await worker.Sqs.SendMessageAsync(new SendMessageRequest
        {
            QueueUrl = await worker.QueueUrlAsync(QueueNames.Events),
            MessageBody = JsonSerializer.Serialize(payload, Json),
            MessageAttributes = new Dictionary<string, MessageAttributeValue>
            {
                [MessageAttributes.Type] = new() { DataType = "String", StringValue = type },
                [MessageAttributes.MessageId] = new() { DataType = "String", StringValue = Guid.NewGuid().ToString() },
                [MessageAttributes.TenantId] = new() { DataType = "String", StringValue = tenant.ToString() },
            },
        }, Ct);

    private static async Task<Dictionary<string, AttributeValue>> HeaderAsync(Guid tenant, Guid menuId)
    {
        var response = await DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = DynamoDbFixture.Table(MenusTable.Name),
            Key = new Dictionary<string, AttributeValue>
            {
                ["PK"] = new(DynamoKeys.TenantPartition(tenant)),
                ["SK"] = new(DynamoKeys.Key("MENU", menuId.ToString("D"))),
            },
            ConsistentRead = true,
        }, Ct);
        return response.Item ?? [];
    }
}
