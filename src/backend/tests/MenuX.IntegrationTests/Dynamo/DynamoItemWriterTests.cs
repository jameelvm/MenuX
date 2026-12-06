using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Catalog.Infrastructure;
using MenuX.Infrastructure.Dynamo;
using MenuX.Media.Infrastructure;

namespace MenuX.IntegrationTests.Dynamo;

/// <summary>
/// DynamoItemWriter against DynamoDB Local (ADR-09; TI-1, TI-2, TI-7, TI-9, F5). Protected test group:
/// tenant isolation and deletion completeness (doc 10 §12.2).
/// </summary>
public sealed class DynamoItemWriterTests(DynamoDbFixture dynamo) : IDisposable
{
    private readonly Microsoft.Extensions.DependencyInjection.ServiceProvider _services = dynamo.Services();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string CatalogTableName = DynamoDbFixture.Table(CatalogTable.Name);

    public void Dispose() => _services.Dispose();

    [Fact]
    public async Task Create_sets_tenant_tags_and_version_and_never_overwrites()
    {
        var tenant = Guid.CreateVersion7();
        var writer = DynamoDbFixture.WriterFor(_services, tenant);
        var key = ItemKey(tenant);

        await writer.ExecuteAsync(writer.Create(CatalogTable.Name, key, Attrs(("status", "ACTIVE"))), Ct);

        var item = await GetAsync(key);
        Assert.NotNull(item);
        Assert.Equal($"T#{tenant:D}", item["TENANT_PK"].S);
        Assert.Equal($"{key.Pk}|{key.Sk}", item["TENANT_SK"].S);
        Assert.Equal("1", item["version"].N);

        await Assert.ThrowsAsync<ConditionalCheckFailedException>(() =>
            writer.ExecuteAsync(writer.Create(CatalogTable.Name, key, Attrs(("status", "ARCHIVED"))), Ct));
        Assert.Equal("ACTIVE", (await GetAsync(key))!["status"].S);
    }

    [Fact]
    public async Task Update_of_a_missing_item_fails_instead_of_creating_an_untagged_item()
    {
        var tenant = Guid.CreateVersion7();
        var writer = DynamoDbFixture.WriterFor(_services, tenant);
        var key = ItemKey(tenant);

        await Assert.ThrowsAsync<ConditionalCheckFailedException>(() =>
            writer.ExecuteAsync(writer.Update(CatalogTable.Name, key, new DynamoUpdate().Set("status", new AttributeValue("ACTIVE"))), Ct));

        Assert.Null(await GetAsync(key)); // TI-1: no accidental upsert
    }

    [Fact]
    public async Task Versioned_update_and_replace_require_the_expected_version_and_keep_the_tags()
    {
        var tenant = Guid.CreateVersion7();
        var writer = DynamoDbFixture.WriterFor(_services, tenant);
        var key = ItemKey(tenant);
        await writer.ExecuteAsync(writer.Create(CatalogTable.Name, key, Attrs(("status", "ACTIVE"))), Ct);

        await Assert.ThrowsAsync<ConditionalCheckFailedException>(() =>
            writer.ExecuteAsync(writer.Update(CatalogTable.Name, key, new DynamoUpdate().Set("status", new AttributeValue("X")), expectedVersion: 7), Ct));

        await writer.ExecuteAsync(writer.Update(CatalogTable.Name, key,
            new DynamoUpdate().Set("status", new AttributeValue("ARCHIVED")).Remove("note"), expectedVersion: 1), Ct);
        var updated = (await GetAsync(key))!;
        Assert.Equal("ARCHIVED", updated["status"].S);
        Assert.Equal("2", updated["version"].N);
        Assert.Equal($"T#{tenant:D}", updated["TENANT_PK"].S);

        await writer.ExecuteAsync(writer.Replace(CatalogTable.Name, key, Attrs(("status", "ACTIVE")), expectedVersion: 2), Ct);
        var replaced = (await GetAsync(key))!;
        Assert.Equal("3", replaced["version"].N);
        Assert.Equal($"{key.Pk}|{key.Sk}", replaced["TENANT_SK"].S);
        await Assert.ThrowsAsync<ConditionalCheckFailedException>(() =>
            writer.ExecuteAsync(writer.Replace(CatalogTable.Name, ItemKey(tenant), Attrs(("status", "ACTIVE")), expectedVersion: 1), Ct));
    }

    [Fact]
    public async Task Intentional_upserts_create_items_with_tenant_tags()
    {
        var tenant = Guid.CreateVersion7();
        var writer = DynamoDbFixture.WriterFor(_services, tenant);
        var counter = new DynamoItemKey($"T#{tenant:D}", "COUNTER#items");

        for (var i = 0; i < 2; i++)
        {
            await writer.ExecuteAsync(writer.UpsertUpdate(CatalogTable.Name, counter,
                new DynamoUpdate().Add("count", new AttributeValue { N = "1" }), IntentionalUpsert.Counter), Ct);
        }

        var item = (await GetAsync(counter))!;
        Assert.Equal("2", item["count"].N);
        Assert.Equal($"T#{tenant:D}", item["TENANT_PK"].S);
        Assert.Equal($"{counter.Pk}|{counter.Sk}", item["TENANT_SK"].S);
    }

    [Fact]
    public async Task A_transaction_is_all_or_nothing()
    {
        var tenant = Guid.CreateVersion7();
        var writer = DynamoDbFixture.WriterFor(_services, tenant);
        var item = ItemKey(tenant);
        var outbox = new DynamoItemKey($"T#{tenant:D}#OUTBOX", $"EVT#{Guid.CreateVersion7():N}");
        var missingGuard = new DynamoItemKey($"T#{tenant:D}", "TENANTGUARD");

        await Assert.ThrowsAsync<TransactionCanceledException>(() => writer.TransactAsync(
        [
            writer.Create(CatalogTable.Name, item, Attrs(("status", "ACTIVE"))),
            writer.Create(CatalogTable.Name, outbox, Attrs(("type", "ItemChanged"))),
            writer.ConditionCheck(CatalogTable.Name, missingGuard, new DynamoCondition("attribute_exists(PK)")),
        ], cancellationToken: Ct));

        Assert.Null(await GetAsync(item));
        Assert.Null(await GetAsync(outbox));

        await writer.TransactAsync([writer.Create(CatalogTable.Name, item, Attrs(("status", "ACTIVE"))), writer.Create(CatalogTable.Name, outbox, Attrs(("type", "ItemChanged")))], cancellationToken: Ct);
        Assert.NotNull(await GetAsync(item));
        Assert.Equal($"T#{tenant:D}", (await GetAsync(outbox))!["TENANT_PK"].S); // child partition tagged too
    }

    [Fact]
    public async Task TenantIndex_finds_every_partition_of_a_tenant_and_the_batch_purge_deletes_them_only()
    {
        var tenant = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        var writer = DynamoDbFixture.WriterFor(_services, tenant);
        var otherWriter = DynamoDbFixture.WriterFor(_services, other);

        // 60 items in the root partition and in a child partition (a Query on PK = T#t can't reach the child).
        for (var i = 0; i < 40; i++)
        {
            await writer.ExecuteAsync(writer.Create(CatalogTable.Name, ItemKey(tenant), Attrs(("status", "ACTIVE"))), Ct);
        }

        for (var i = 0; i < 20; i++)
        {
            await writer.ExecuteAsync(writer.Create(CatalogTable.Name, new DynamoItemKey($"T#{tenant:D}#OUTBOX", $"EVT#{Guid.CreateVersion7():N}"), Attrs(("type", "x"))), Ct);
        }

        await otherWriter.ExecuteAsync(otherWriter.Create(CatalogTable.Name, ItemKey(other), Attrs(("status", "ACTIVE"))), Ct);

        var keys = await TenantIndexKeysAsync(CatalogTableName, tenant);
        Assert.Equal(60, keys.Count);

        Assert.Equal(60, await writer.DeleteBatchAsync(CatalogTable.Name, keys.Concat(keys.Take(5)), Ct)); // duplicates ignored
        Assert.Empty(await TenantIndexKeysAsync(CatalogTableName, tenant));
        Assert.Single(await TenantIndexKeysAsync(CatalogTableName, other));
    }

    [Fact]
    public async Task Media_table_has_its_own_TenantIndex()
    {
        var tenant = Guid.CreateVersion7();
        var writer = DynamoDbFixture.WriterFor(_services, tenant);
        await writer.ExecuteAsync(writer.Create(MediaTable.Name, new DynamoItemKey($"T#{tenant:D}", $"MEDIA#{Guid.CreateVersion7():N}"), Attrs(("status", "PENDING"))), Ct);
        Assert.Single(await TenantIndexKeysAsync(DynamoDbFixture.Table(MediaTable.Name), tenant));
    }

    public static TheoryData<string, Type> Rejections() => new()
    {
        { "other-tenant", typeof(DynamoKeyException) },
        { "user-text-in-key", typeof(DynamoKeyException) },
        { "pipe-in-key", typeof(DynamoKeyException) },
        { "arabic-in-key", typeof(DynamoKeyException) },
        { "empty-segment", typeof(DynamoKeyException) },
        { "set-tenant-pk", typeof(DynamoKeyException) },
        { "remove-tenant-sk", typeof(DynamoKeyException) },
        { "set-pk", typeof(DynamoKeyException) },
        { "version-on-versioned-update", typeof(DynamoKeyException) },
        { "reserved-placeholder", typeof(DynamoKeyException) },
        { "unregistered-table", typeof(DynamoKeyException) },
        { "bad-gsi-key", typeof(DynamoKeyException) },
        { "undefined-upsert", typeof(ArgumentOutOfRangeException) },
        { "no-tenant-context", typeof(InvalidOperationException) },
    };

    [Theory]
    [MemberData(nameof(Rejections))]
    public void Writer_rejects_writes_that_break_the_rules(string rule, Type expected)
    {
        var tenant = Guid.CreateVersion7();
        var writer = DynamoDbFixture.WriterFor(_services, rule == "no-tenant-context" ? null : tenant);
        var root = $"T#{tenant:D}";
        Action act = rule switch
        {
            "other-tenant" => () => writer.Create(CatalogTable.Name, ItemKey(Guid.CreateVersion7()), Attrs()),
            "user-text-in-key" => () => writer.Create(CatalogTable.Name, new DynamoItemKey(root, "ITEM#Chicken Tikka"), Attrs()),
            "pipe-in-key" => () => writer.Create(CatalogTable.Name, new DynamoItemKey(root, "ITEM#a|b"), Attrs()),
            "arabic-in-key" => () => writer.Create(CatalogTable.Name, new DynamoItemKey(root, "ITEM#شاورما"), Attrs()),
            "empty-segment" => () => writer.Create(CatalogTable.Name, new DynamoItemKey(root, "ITEM##1"), Attrs()),
            "set-tenant-pk" => () => writer.Create(CatalogTable.Name, ItemKey(tenant), Attrs(("TENANT_PK", "T#x"))),
            "remove-tenant-sk" => () => writer.Update(CatalogTable.Name, ItemKey(tenant), new DynamoUpdate().Remove("TENANT_SK")),
            "set-pk" => () => writer.Update(CatalogTable.Name, ItemKey(tenant), new DynamoUpdate().Set("PK", new AttributeValue("x"))),
            "version-on-versioned-update" => () => writer.Update(CatalogTable.Name, ItemKey(tenant), new DynamoUpdate().Set("version", new AttributeValue { N = "9" }), expectedVersion: 1),
            "reserved-placeholder" => () => writer.Delete(CatalogTable.Name, ItemKey(tenant), new DynamoCondition("#wx = :v", new Dictionary<string, string> { ["#wx"] = "a" })),
            "unregistered-table" => () => writer.Create("orders", ItemKey(tenant), Attrs()),
            "bad-gsi-key" => () => writer.Create(CatalogTable.Name, ItemKey(tenant), Attrs(("GSI1PK", "T#x#ITEMSTATUS#Active Items"))),
            "undefined-upsert" => () => writer.Upsert(CatalogTable.Name, ItemKey(tenant), Attrs(), (IntentionalUpsert)99),
            "no-tenant-context" => () => writer.Create(CatalogTable.Name, ItemKey(tenant), Attrs()),
            _ => throw new InvalidOperationException(rule),
        };

        Assert.Throws(expected, act);
    }

    [Fact]
    public async Task Coverage_scan_reports_untagged_and_mistagged_items()
    {
        // A scratch table, deleted afterwards so the end-of-run scan stays meaningful for the real tables.
        var table = $"{DynamoDbFixture.TablePrefix}-scratch-{Guid.NewGuid():N}";
        await dynamo.Client.CreateTableAsync(DynamoTableProvisioner.Definition(table, new DynamoTableDefinition("scratch")), Ct);
        try
        {
            var tenant = Guid.CreateVersion7();
            // Raw SDK writes are allowed here: tests are outside the architecture rule, and this is the point.
            await dynamo.Client.PutItemAsync(table, Raw(("PK", $"T#{tenant:D}"), ("SK", "ITEM#untagged")), Ct);
            await dynamo.Client.PutItemAsync(table, Raw(("PK", $"T#{tenant:D}"), ("SK", "ITEM#wrong-sk"), ("TENANT_PK", $"T#{tenant:D}"), ("TENANT_SK", "x|y")), Ct);
            await dynamo.Client.PutItemAsync(table, Raw(("PK", $"T#{tenant:D}"), ("SK", "ITEM#ok"), ("TENANT_PK", $"T#{tenant:D}"), ("TENANT_SK", $"T#{tenant:D}|ITEM#ok")), Ct);
            await dynamo.Client.PutItemAsync(table, Raw(("PK", "PLATFORM#config"), ("SK", "V1")), Ct);

            var violations = await TenantCoverageScan.FindViolationsAsync(dynamo.Client, [("scratch", "NOTHING#")], [table]);
            Assert.Equal(3, violations.Count);
            Assert.Contains(violations, v => v.Contains("ITEM#untagged", StringComparison.Ordinal));
            Assert.Contains(violations, v => v.Contains("ITEM#wrong-sk", StringComparison.Ordinal));
            Assert.DoesNotContain(violations, v => v.Contains("ITEM#ok", StringComparison.Ordinal));

            // An allow-listed platform item passes.
            var allowed = await TenantCoverageScan.FindViolationsAsync(dynamo.Client, [(table, "PLATFORM#")], [table]);
            Assert.Equal(2, allowed.Count);
        }
        finally
        {
            await dynamo.Client.DeleteTableAsync(table, Ct);
        }
    }

    private static DynamoItemKey ItemKey(Guid tenant) => new($"T#{tenant:D}", $"ITEM#{Guid.CreateVersion7():N}");

    private static Dictionary<string, AttributeValue> Attrs(params (string Name, string Value)[] values) =>
        values.ToDictionary(v => v.Name, v => new AttributeValue(v.Value), StringComparer.Ordinal);

    private static Dictionary<string, AttributeValue> Raw(params (string Name, string Value)[] values) => Attrs(values);

    private async Task<Dictionary<string, AttributeValue>?> GetAsync(DynamoItemKey key)
    {
        var response = await dynamo.Client.GetItemAsync(CatalogTableName,
            new Dictionary<string, AttributeValue> { ["PK"] = new(key.Pk), ["SK"] = new(key.Sk) }, consistentRead: true, Ct);
        return response.IsItemSet ? response.Item : null;
    }

    private async Task<List<DynamoItemKey>> TenantIndexKeysAsync(string table, Guid tenant)
    {
        var keys = new List<DynamoItemKey>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await dynamo.Client.QueryAsync(new QueryRequest
            {
                TableName = table,
                IndexName = DynamoKeys.TenantIndex,
                KeyConditionExpression = "TENANT_PK = :t",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = new($"T#{tenant:D}") },
                ExclusiveStartKey = start,
            }, Ct);
            keys.AddRange((page.Items ?? []).Select(i => new DynamoItemKey(i["PK"].S, i["SK"].S)));
            start = page.LastEvaluatedKey is { Count: > 0 } last ? last : null;
        }
        while (start is not null);

        return keys;
    }
}
