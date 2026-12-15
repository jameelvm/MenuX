using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Amazon.SQS.Model;
using MenuX.Catalog.Contracts;
using MenuX.Catalog.Infrastructure;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.IntegrationTests.Worker;
using MenuX.Menus.Endpoints;
using MenuX.Menus.Infrastructure;

namespace MenuX.IntegrationTests.Menus;

/// <summary>
/// Protected test group 7 (doc 10 §12.2; F3 approved 2026-12-06): catalog change events are written only
/// with a successful item or group write; Menu Authoring flags existing affected menus; duplicate and
/// out-of-order delivery leave the same result for the editor (each delivery adds 1 to <c>changeSeq</c> since
/// D5-2); the handler never creates menu records; events for
/// inactive tenants are dropped. "Never by purges" is covered by the tenant deletion test (the purged
/// catalog partition holds no OUTBOX item afterwards).
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class CatalogChangeEventsTests(PostgresFixture db, LocalStackFixture localStack) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ApiFactory _api = new(db);

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task An_item_edit_flags_only_the_menus_that_place_it_without_touching_their_draft_version()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var (editor, tenant, item, uses) = await SetUpAsync("events-item-edit");
        using var _ = editor;
        var other = await CreateMenuAsync(editor, tenant, "Other");
        await ResetFlagAsync(tenant, uses.Id);
        await ResetFlagAsync(tenant, other.Id);
        var before = await CatalogEventsAsync(tenant);

        var response = await editor.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item}", tenant, CatalogBodies.Item("Cheeseburger", version: 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var written = (await CatalogEventsAsync(tenant)).Except(before).ToList();
        Assert.Equal([CatalogEvents.ItemChanged], written.Select(e => e.Type)); // exactly one, with the write

        await DeliverAsync(worker, tenant);
        var flagged = await HeaderAsync(tenant, uses.Id);
        Assert.True(flagged["hasUnpublishedChanges"].BOOL);
        Assert.Equal(uses.DraftVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), flagged["draftVersion"].N); // no editor conflict
        Assert.False((await HeaderAsync(tenant, other.Id))["hasUnpublishedChanges"].BOOL);
    }

    [Fact]
    public async Task Archive_restore_and_modifier_group_changes_flag_the_affected_menus()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var editor = await _api.SignInAsync("events-archive-group");
        var tenant = await editor.CreateTenantAsync();
        var group = await editor.CreateModifierGroupAsync(tenant);
        var item = await editor.CreateCatalogItemAsync(tenant, groupId: group);
        var menu = await PlaceAsync(editor, tenant, item);

        await ResetFlagAsync(tenant, menu.Id);
        Assert.Equal(HttpStatusCode.OK, (await editor.SendAsync(HttpMethod.Post, $"/api/catalog/items/{item}/archive", tenant, new { version = 1 })).StatusCode);
        Assert.Equal(CatalogEvents.ItemArchived, (await CatalogEventsAsync(tenant)).Last().Type);
        await DeliverAsync(worker, tenant);
        Assert.True((await HeaderAsync(tenant, menu.Id))["hasUnpublishedChanges"].BOOL);

        await ResetFlagAsync(tenant, menu.Id);
        Assert.Equal(HttpStatusCode.OK, (await editor.SendAsync(HttpMethod.Post, $"/api/catalog/items/{item}/restore", tenant, new { version = 2 })).StatusCode);
        await DeliverAsync(worker, tenant);
        Assert.True((await HeaderAsync(tenant, menu.Id))["hasUnpublishedChanges"].BOOL);

        // The group isn't on the menu; the item that references it is.
        await ResetFlagAsync(tenant, menu.Id);
        Assert.Equal(HttpStatusCode.OK, (await editor.SendAsync(HttpMethod.Put, $"/api/catalog/modifier-groups/{group}", tenant, CatalogBodies.Group("Dips", version: 1))).StatusCode);
        Assert.Equal(CatalogEvents.ModifierGroupChanged, (await CatalogEventsAsync(tenant)).Last().Type);
        await DeliverAsync(worker, tenant);
        Assert.True((await HeaderAsync(tenant, menu.Id))["hasUnpublishedChanges"].BOOL);
    }

    [Fact]
    public async Task Rejected_writes_write_no_event()
    {
        using var editor = await _api.SignInAsync("events-rejected");
        var tenant = await editor.CreateTenantAsync();
        var item = await editor.CreateCatalogItemAsync(tenant);
        var group = await editor.CreateModifierGroupAsync(tenant);
        var before = await CatalogEventsAsync(tenant);
        Assert.Equal([CatalogEvents.ItemChanged, CatalogEvents.ModifierGroupChanged], before.Select(e => e.Type)); // the two creates
        Assert.Equal(HttpStatusCode.OK, (await editor.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item}", tenant, CatalogBodies.Item("Ok", version: 1))).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await editor.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item}", tenant, CatalogBodies.Item("Stale", version: 1))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await editor.SendAsync(HttpMethod.Post, $"/api/catalog/items/{item}/archive", tenant, new { version = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item}", tenant, CatalogBodies.Item(string.Empty, version: 2))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await editor.SendAsync(HttpMethod.Put, $"/api/catalog/modifier-groups/{group}", tenant, CatalogBodies.Group("Stale", version: 7))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.SendAsync(HttpMethod.Put, $"/api/catalog/items/{Guid.NewGuid()}", tenant, CatalogBodies.Item("Ghost", version: 1))).StatusCode);

        Assert.Equal(before.Count + 1, (await CatalogEventsAsync(tenant)).Count); // only the successful update
    }

    [Fact]
    public async Task Duplicate_and_out_of_order_delivery_leave_the_same_result()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var (editor, tenant, item, menu) = await SetUpAsync("events-order");
        using var _ = editor;
        await ResetFlagAsync(tenant, menu.Id);

        var changed = Guid.CreateVersion7();
        await SendAsync(worker, tenant, CatalogEvents.ItemChanged, new ItemChangedEvent(item, 3), changed);
        Assert.True(await worker.DrainAsync(QueueNames.Events) >= 1);
        var once = await HeaderAsync(tenant, menu.Id);
        Assert.True(once["hasUnpublishedChanges"].BOOL);

        // The same message again, then older events arriving late.
        await SendAsync(worker, tenant, CatalogEvents.ItemChanged, new ItemChangedEvent(item, 3), changed);
        await SendAsync(worker, tenant, CatalogEvents.ItemArchived, new ItemArchivedEvent(item, 2, Archived: true), Guid.CreateVersion7());
        await SendAsync(worker, tenant, CatalogEvents.ItemChanged, new ItemChangedEvent(item, 1), Guid.CreateVersion7());
        Assert.True(await worker.DrainAsync(QueueNames.Events) >= 3);
        var after = await HeaderAsync(tenant, menu.Id);

        // Same result for the editor: flag still true, same draft version, no other header change. Since D5-2 (slice
        // 5b) every delivery adds 1 to changeSeq, duplicates included: a source change is never lost, and a
        // publish that captured an older value only fails to clear the flag (the safe side).
        Assert.Equal(Snapshot(Without(once, "changeSeq")), Snapshot(Without(after, "changeSeq")));
        Assert.Equal(long.Parse(once["changeSeq"].N, CultureInfo.InvariantCulture) + 3, long.Parse(after["changeSeq"].N, CultureInfo.InvariantCulture));
        Assert.Equal(menu.DraftVersion, (await editor.GetJsonAsync<MenuDraftResponse>($"/api/menus/{menu.Id}", tenant)).DraftVersion);
    }

    [Fact]
    public async Task The_handler_never_creates_menu_records()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var (editor, tenant, item, menu) = await SetUpAsync("events-no-create");
        using var _ = editor;
        var unplaced = await editor.CreateCatalogItemAsync(tenant, name: "Unplaced");

        // The menu header disappears (as in a purge in progress) while its placement is still indexed.
        await using (var services = DynamoDbFixture.Current.Services())
        {
            var writer = DynamoDbFixture.WriterFor(services, tenant);
            await writer.ExecuteAsync(writer.Delete(MenusTable.Name, HeaderKey(tenant, menu.Id)), Ct);
        }

        var itemsBefore = await MenusTableCountAsync(tenant);
        await SendAsync(worker, tenant, CatalogEvents.ItemChanged, new ItemChangedEvent(item, 2), Guid.CreateVersion7());
        await SendAsync(worker, tenant, CatalogEvents.ItemChanged, new ItemChangedEvent(unplaced, 1), Guid.CreateVersion7());
        await SendAsync(worker, tenant, CatalogEvents.ModifierGroupChanged, new ModifierGroupChangedEvent(Guid.NewGuid(), 1), Guid.CreateVersion7());
        Assert.True(await worker.DrainAsync(QueueNames.Events) >= 3);

        Assert.Empty(await HeaderAsync(tenant, menu.Id));
        Assert.Equal(itemsBefore, await MenusTableCountAsync(tenant));
        Assert.Equal((0, 0), await worker.CountAsync(await worker.DeadLetterUrlAsync(QueueNames.Events))); // handled, not failed
    }

    [Fact]
    public async Task Events_for_inactive_tenants_are_dropped()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var (editor, tenant, item, menu) = await SetUpAsync("events-inactive");
        using var _ = editor;
        await ResetFlagAsync(tenant, menu.Id);

        await TestDb.SetTenantStatusAsync(db, tenant, "suspended");
        await SendAsync(worker, tenant, CatalogEvents.ItemChanged, new ItemChangedEvent(item, 2), Guid.CreateVersion7());
        Assert.True(await worker.DrainAsync(QueueNames.Events) >= 1);
        Assert.False((await HeaderAsync(tenant, menu.Id))["hasUnpublishedChanges"].BOOL);

        await TestDb.SetTenantStatusAsync(db, tenant, "deleting");
        await SendAsync(worker, tenant, CatalogEvents.ItemArchived, new ItemArchivedEvent(item, 3, Archived: true), Guid.CreateVersion7());
        Assert.True(await worker.DrainAsync(QueueNames.Events) >= 1);
        Assert.False((await HeaderAsync(tenant, menu.Id))["hasUnpublishedChanges"].BOOL);
    }

    // ---- helpers -----------------------------------------------------------------------------------

    /// <summary>A tenant with one item placed on one menu.</summary>
    private async Task<(ApiClient Editor, Guid Tenant, Guid Item, MenuDraftResponse Menu)> SetUpAsync(string name)
    {
        var editor = await _api.SignInAsync(name);
        var tenant = await editor.CreateTenantAsync();
        var item = await editor.CreateCatalogItemAsync(tenant);
        return (editor, tenant, item, await PlaceAsync(editor, tenant, item));
    }

    private static async Task<MenuDraftResponse> PlaceAsync(ApiClient editor, Guid tenant, Guid item)
    {
        var menu = await CreateMenuAsync(editor, tenant, "Lunch");
        var response = await editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections", tenant,
            new { name = new Dictionary<string, string> { ["en-US"] = "Mains" }, draftVersion = menu.DraftVersion });
        menu = (await response.Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!;
        response = await editor.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{menu.Sections[0].Id}/items", tenant,
            new { itemId = item, draftVersion = menu.DraftVersion });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!;
    }

    private static async Task<MenuDraftResponse> CreateMenuAsync(ApiClient editor, Guid tenant, string name)
    {
        var response = await editor.SendAsync(HttpMethod.Post, "/api/menus", tenant, new { name = new Dictionary<string, string> { ["en-US"] = name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MenuDraftResponse>(Ct))!;
    }

    /// <summary>Clears the flag, as a completed publish will (week 5), so the handler's effect is visible.</summary>
    private static async Task ResetFlagAsync(Guid tenant, Guid menuId)
    {
        await using var services = DynamoDbFixture.Current.Services();
        var writer = DynamoDbFixture.WriterFor(services, tenant);
        await writer.ExecuteAsync(writer.Update(MenusTable.Name, HeaderKey(tenant, menuId),
            new DynamoUpdate().Set("hasUnpublishedChanges", new AttributeValue { BOOL = false })), Ct);
    }

    /// <summary>Relays this tenant's catalog OUTBOX items to SQS and processes the events queue.</summary>
    private static async Task DeliverAsync(WorkerHarness worker, Guid tenant)
    {
        // The relay is shared with other tests' leftover items: pass until all of this tenant's are sent.
        for (var pass = 0; pass < 50 && (await CatalogEventsAsync(tenant)).Any(e => e.Unsent); pass++)
        {
            await worker.RelayDynamoAsync();
        }

        Assert.DoesNotContain(await CatalogEventsAsync(tenant), e => e.Unsent);
        await worker.DrainAsync(QueueNames.Events, maxPolls: 100);
    }

    private static async Task SendAsync(WorkerHarness worker, Guid tenant, string type, object payload, Guid messageId) =>
        await worker.Sqs.SendMessageAsync(new SendMessageRequest
        {
            QueueUrl = await worker.QueueUrlAsync(QueueNames.Events),
            MessageBody = JsonSerializer.Serialize(payload, Json),
            MessageAttributes = new Dictionary<string, MessageAttributeValue>
            {
                [MessageAttributes.Type] = new() { DataType = "String", StringValue = type },
                [MessageAttributes.MessageId] = new() { DataType = "String", StringValue = messageId.ToString() },
                [MessageAttributes.TenantId] = new() { DataType = "String", StringValue = tenant.ToString() },
            },
        }, Ct);

    private sealed record CatalogEvent(string Sk, string Type, bool Unsent);

    /// <summary>The tenant's catalog OUTBOX items, oldest first (keys are UUIDv7).</summary>
    private static async Task<List<CatalogEvent>> CatalogEventsAsync(Guid tenant)
    {
        var response = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
        {
            TableName = DynamoDbFixture.Table(CatalogTable.Name),
            KeyConditionExpression = "PK = :p",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":p"] = new($"{DynamoKeys.TenantPartition(tenant)}#OUTBOX") },
            ConsistentRead = true,
        }, Ct);
        return [.. response.Items.Select(i => new CatalogEvent(i["SK"].S, i["type"].S, i.ContainsKey(DynamoKeys.Gsi2Pk)))];
    }

    private static DynamoItemKey HeaderKey(Guid tenant, Guid menuId) =>
        new(DynamoKeys.TenantPartition(tenant), DynamoKeys.Key("MENU", menuId.ToString("D")));

    private static async Task<Dictionary<string, AttributeValue>> HeaderAsync(Guid tenant, Guid menuId)
    {
        var key = HeaderKey(tenant, menuId);
        var response = await DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = DynamoDbFixture.Table(MenusTable.Name),
            Key = new Dictionary<string, AttributeValue> { ["PK"] = new(key.Pk), ["SK"] = new(key.Sk) },
            ConsistentRead = true,
        }, Ct);
        return response.Item ?? [];
    }

    private static Dictionary<string, AttributeValue> Without(Dictionary<string, AttributeValue> item, string attribute) =>
        item.Where(a => a.Key != attribute).ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);

    private static string Snapshot(Dictionary<string, AttributeValue> item) =>
        string.Join("|", item.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={a.Value.S}{a.Value.N}{a.Value.BOOL}{a.Value.IsBOOLSet}{a.Value.L?.Count}{a.Value.M?.Count}"));

    private static async Task<int> MenusTableCountAsync(Guid tenant)
    {
        var response = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
        {
            TableName = DynamoDbFixture.Table(MenusTable.Name),
            IndexName = DynamoKeys.TenantIndex,
            KeyConditionExpression = "TENANT_PK = :t",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = new(DynamoKeys.TenantPartition(tenant)) },
            Select = Amazon.DynamoDBv2.Select.COUNT,
        }, Ct);
        return response.Count ?? 0;
    }
}
