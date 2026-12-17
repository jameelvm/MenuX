using Amazon.DynamoDBv2.Model;
using Amazon.SQS.Model;
using MenuX.Catalog.Infrastructure;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.IntegrationTests.Dynamo;
using MenuX.Media.Infrastructure;
using MenuX.Menus.Infrastructure;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Deletion;

namespace MenuX.IntegrationTests.Worker;

/// <summary>
/// Week-2 deletion framework skeleton (doc 07 §7.3, doc 08 §4.1): supervisor → outbox → relay → SQS
/// <c>tenancy</c> queue → purge handler per module → finalize. The start of protected group 3 (doc 10
/// §12.2): two tenants with the other tenant intact, a multi-tenant user, duplicate tasks, crash recovery
/// via an expired lease, and no downstream messages from purging. Week 8 adds DynamoDB, S3, verification
/// passes and identity-provider accounts.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class TenantDeletionSkeletonTests(PostgresFixture db, LocalStackFixture localStack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid OwnerRole = Guid.Parse("0193a000-0000-7000-8000-000000000001");

    private string Admin => db.AdminConnectionString;

    /// <summary>The tenant's own outbox rows (other tests write outbox rows for their tenants at the same time).</summary>
    private Task<long> TenantOutboxCountAsync(Guid tenant) =>
        Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t", ("t", tenant));

    [Fact]
    public async Task Deleting_a_tenant_purges_its_data_keeps_the_other_tenant_and_shared_users()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var doomed = await Sql.CreateTenantAsync(Admin);
        var survivor = await Sql.CreateTenantAsync(Admin);
        var soleUser = await CreateUserAsync();
        var sharedUser = await CreateUserAsync();
        await SeedTenantDataAsync(doomed, soleUser, sharedUser);
        await SeedTenantDataAsync(survivor, sharedUser);
        await SeedCatalogAsync(doomed, 30);
        await SeedCatalogAsync(survivor, 3);
        await SeedMediaAsync(doomed, 3);
        await SeedMediaAsync(survivor, 2);
        await SeedMenusAsync(doomed, 4);
        await SeedMenusAsync(survivor, 1);
        await SeedPublishingAsync(doomed);
        await SeedPublishingAsync(survivor);

        // Grace period over (the request flow itself comes later).
        await RequestDeletionAsync(doomed, DateTimeOffset.UtcNow.AddDays(-31));

        await worker.RunSupervisorAsync();
        Assert.Equal("deleting", await StatusAsync(doomed));
        var jobId = await Sql.ScalarAsync<Guid>(Admin, "SELECT id FROM tenancy.tenant_deletion_jobs WHERE tenant_id = @t", ("t", doomed));
        Assert.Equal(7L, await Sql.ScalarAsync<long>(Admin,
            "SELECT count(*) FROM tenancy.tenant_deletion_module_status WHERE job_id = @j AND status = 'pending'", ("j", jobId)));

        await worker.RelayUntilSentAsync(doomed);
        Assert.True(await worker.DrainAsync(QueueNames.Tenancy) >= 7); // shared queue: the status rows below are the proof
        Assert.Equal(7L, await Sql.ScalarAsync<long>(Admin,
            "SELECT count(*) FROM tenancy.tenant_deletion_module_status WHERE job_id = @j AND status = 'done' AND lease_owner IS NULL", ("j", jobId)));

        await worker.RunSupervisorAsync();
        Assert.Equal("deleted", await StatusAsync(doomed));
        Assert.Equal("completed", await Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenant_deletion_jobs WHERE id = @j", ("j", jobId)));

        // Nothing of the deleted tenant remains in the PostgreSQL stores built so far.
        foreach (var table in TenantTables)
        {
            Assert.Equal(0L, await CountAsync(table, doomed));
        }

        Assert.Equal(0L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM identity.roles WHERE tenant_id = @t", ("t", doomed)));
        Assert.Equal(0L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t", ("t", doomed)));
        Assert.False(await UserExistsAsync(soleUser));

        // The other tenant and the multi-tenant user are intact.
        Assert.Equal("active", await StatusAsync(survivor));
        foreach (var table in TenantTables)
        {
            Assert.True(await CountAsync(table, survivor) > 0, $"{table} lost rows of the other tenant.");
        }

        Assert.True(await UserExistsAsync(sharedUser));
        Assert.Equal(1L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM identity.memberships WHERE user_id = @u", ("u", sharedUser)));

        // DynamoDB catalog (TenantIndex purge): nothing of the deleted tenant, the other tenant intact.
        // The count includes OUTBOX items: the purge wrote no catalog change event (F3; doc 10 §12.2 item 7).
        Assert.Equal(0, await CatalogItemCountAsync(doomed));
        Assert.Equal(3, await CatalogItemCountAsync(survivor));

        // Media: every object version under the tenant prefix and every item; the other tenant intact.
        Assert.Equal(0, await MediaObjectVersionCountAsync(doomed));
        Assert.Equal(0, await TenantItemCountAsync(MediaTable.Name, doomed));
        Assert.Equal(4, await MediaObjectVersionCountAsync(survivor)); // 2 objects, each overwritten once
        Assert.Equal(2, await TenantItemCountAsync(MediaTable.Name, survivor));

        // Menus: headers, META and child-partition items (sections) found through TenantIndex.
        Assert.Equal(0, await TenantItemCountAsync(MenusTable.Name, doomed));
        Assert.Equal(3, await TenantItemCountAsync(MenusTable.Name, survivor)); // header + META + section

        // Publishing: the tenant's items (TenantIndex purge); the other tenant intact.
        Assert.Equal(0, await TenantItemCountAsync(PublishingTable.Name, doomed));
        Assert.Equal(2, await TenantItemCountAsync(PublishingTable.Name, survivor));
    }

    /// <summary>Publishing data for a tenant through the production writer: a CURRENT pointer and a published version.</summary>
    private static async Task SeedPublishingAsync(Guid tenantId)
    {
        await using var services = DynamoDbFixture.Current.Services();
        var writer = DynamoDbFixture.WriterFor(services, tenantId);
        var menuPartition = $"{DynamoKeys.TenantPartition(tenantId)}#{DynamoKeys.Key("M", Guid.CreateVersion7().ToString("D"))}";
        await writer.TransactAsync(
        [
            writer.Create(PublishingTable.Name, new DynamoItemKey(menuPartition, "VER#0000000001"), new Dictionary<string, AttributeValue> { ["status"] = new("LIVE") }),
            writer.Create(PublishingTable.Name, new DynamoItemKey(menuPartition, "CURRENT"), new Dictionary<string, AttributeValue> { ["status"] = new("LIVE") }),
        ], cancellationToken: Ct);
    }

    /// <summary>Menu data for a tenant through the production writer: header, META and a section per menu.</summary>
    private static async Task SeedMenusAsync(Guid tenantId, int count)
    {
        await using var services = DynamoDbFixture.Current.Services();
        var writer = DynamoDbFixture.WriterFor(services, tenantId);
        for (var i = 0; i < count; i++)
        {
            var menu = Guid.CreateVersion7().ToString("D");
            var root = DynamoKeys.TenantPartition(tenantId);
            var partition = $"{root}#{DynamoKeys.Key("M", menu)}";
            await writer.TransactAsync(
            [
                writer.Create(MenusTable.Name, new DynamoItemKey(root, DynamoKeys.Key("MENU", menu)), new Dictionary<string, AttributeValue> { ["status"] = new("draft") }),
                writer.Create(MenusTable.Name, new DynamoItemKey(partition, "META"), new Dictionary<string, AttributeValue> { ["entity"] = new("META") }),
                writer.Create(MenusTable.Name, new DynamoItemKey(partition, DynamoKeys.Key("SEC", Guid.CreateVersion7().ToString("D"))),
                    new Dictionary<string, AttributeValue> { ["sortOrder"] = new("V") }),
            ], cancellationToken: Ct);
        }
    }

    /// <summary>
    /// Media data for a tenant: items through the production writer and S3 objects written twice, so the
    /// versioned bucket holds old versions the purge must remove too (TI-11).
    /// </summary>
    private async Task SeedMediaAsync(Guid tenantId, int count)
    {
        await using var services = DynamoDbFixture.Current.Services();
        var writer = DynamoDbFixture.WriterFor(services, tenantId);
        for (var i = 0; i < count; i++)
        {
            var assetId = Guid.CreateVersion7();
            var key = new DynamoItemKey(DynamoKeys.TenantPartition(tenantId), DynamoKeys.Key("MEDIA", assetId.ToString("D")));
            await writer.ExecuteAsync(writer.Create(MediaTable.Name, key, new Dictionary<string, AttributeValue> { ["status"] = new("ready") }), Ct);
            for (var v = 0; v < 2; v++)
            {
                await localStack.S3.PutObjectAsync(new Amazon.S3.Model.PutObjectRequest
                {
                    BucketName = LocalStackFixture.S3Options.BucketName(MediaTable.Bucket),
                    Key = MediaStore.SourceKey(tenantId, assetId),
                    ContentBody = $"v{v}",
                }, Ct);
            }
        }
    }

    private async Task<int> MediaObjectVersionCountAsync(Guid tenantId) =>
        (await localStack.S3.ListVersionsAsync(new Amazon.S3.Model.ListVersionsRequest
        {
            BucketName = LocalStackFixture.S3Options.BucketName(MediaTable.Bucket),
            Prefix = MediaStore.TenantPrefix(tenantId),
        }, Ct)).Versions?.Count ?? 0;

    private static async Task<int> TenantItemCountAsync(string table, Guid tenantId)
    {
        var response = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
        {
            TableName = DynamoDbFixture.Table(table),
            IndexName = DynamoKeys.TenantIndex,
            KeyConditionExpression = "TENANT_PK = :t",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = new(DynamoKeys.TenantPartition(tenantId)) },
            Select = Amazon.DynamoDBv2.Select.COUNT,
        }, Ct);
        return response.Count ?? 0;
    }

    /// <summary>Writes catalog items for a tenant through the production writer.</summary>
    private static async Task SeedCatalogAsync(Guid tenantId, int count)
    {
        await using var services = DynamoDbFixture.Current.Services();
        var writer = DynamoDbFixture.WriterFor(services, tenantId);
        for (var i = 0; i < count; i++)
        {
            var key = new DynamoItemKey(DynamoKeys.TenantPartition(tenantId), DynamoKeys.Key("ITEM", Guid.CreateVersion7().ToString("D")));
            await writer.ExecuteAsync(writer.Create(CatalogTable.Name, key, new Dictionary<string, AttributeValue> { ["status"] = new("active") }), Ct);
        }
    }

    /// <summary>Items of the tenant in the catalog table, counted through TenantIndex.</summary>
    private static async Task<int> CatalogItemCountAsync(Guid tenantId)
    {
        var response = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
        {
            TableName = DynamoDbFixture.Table(CatalogTable.Name),
            IndexName = DynamoKeys.TenantIndex,
            KeyConditionExpression = "TENANT_PK = :t",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = new(DynamoKeys.TenantPartition(tenantId)) },
            Select = Amazon.DynamoDBv2.Select.COUNT,
        }, Ct);
        return response.Count ?? 0;
    }

    [Fact]
    public async Task Purging_writes_no_outbox_records_and_duplicate_tasks_are_no_ops()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var doomed = await Sql.CreateTenantAsync(Admin);
        await SeedTenantDataAsync(doomed, await CreateUserAsync());
        await RequestDeletionAsync(doomed, DateTimeOffset.UtcNow.AddDays(-31));

        await worker.RunSupervisorAsync();
        await worker.RelayUntilSentAsync(doomed);
        var outboxBefore = await TenantOutboxCountAsync(doomed);

        // Capture one task and deliver it again after the purge has finished (at-least-once delivery).
        var url = await worker.QueueUrlAsync(QueueNames.Tenancy);
        var copy = (await worker.PeekAsync(url)).First(m => WorkerHarness.IsForTenant(m, doomed));
        await worker.DrainAsync(QueueNames.Tenancy);
        var doneAt = await Sql.ScalarAsync<DateTime>(Admin,
            "SELECT max(ms.updated_at) FROM tenancy.tenant_deletion_module_status ms JOIN tenancy.tenant_deletion_jobs j ON j.id = ms.job_id WHERE j.tenant_id = @t",
            ("t", doomed));

        await worker.Sqs.SendMessageAsync(new SendMessageRequest
        {
            QueueUrl = url,
            MessageBody = copy.Body,
            MessageAttributes = copy.MessageAttributes,
        }, Ct);
        Assert.True(await worker.DrainAsync(QueueNames.Tenancy) >= 1);

        // TI-5: purging produced no new outbox records; the duplicate changed nothing.
        Assert.Equal(outboxBefore, await TenantOutboxCountAsync(doomed));
        Assert.Equal(doneAt, await Sql.ScalarAsync<DateTime>(Admin,
            "SELECT max(ms.updated_at) FROM tenancy.tenant_deletion_module_status ms JOIN tenancy.tenant_deletion_jobs j ON j.id = ms.job_id WHERE j.tenant_id = @t",
            ("t", doomed)));
        Assert.Equal(0L, await Sql.ScalarAsync<long>(Admin,
            "SELECT count(*) FROM tenancy.tenant_deletion_module_status ms JOIN tenancy.tenant_deletion_jobs j ON j.id = ms.job_id WHERE j.tenant_id = @t AND ms.attempts <> 1",
            ("t", doomed)));
    }

    [Fact]
    public async Task A_module_row_left_running_by_a_crashed_worker_is_reclaimed_after_its_lease_expires()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var doomed = await Sql.CreateTenantAsync(Admin);
        await SeedTenantDataAsync(doomed, await CreateUserAsync());
        await RequestDeletionAsync(doomed, DateTimeOffset.UtcNow.AddDays(-31));
        await worker.RunSupervisorAsync();
        var jobId = await Sql.ScalarAsync<Guid>(Admin, "SELECT id FROM tenancy.tenant_deletion_jobs WHERE tenant_id = @t", ("t", doomed));

        // A worker claimed the identity row and crashed: the lease is still valid, so a delivery now is a no-op.
        await Sql.ExecuteAsync(Admin,
            "UPDATE tenancy.tenant_deletion_module_status SET status = 'running', lease_owner = 'crashed', lease_until = now() + interval '10 minutes', attempts = 1 WHERE job_id = @j AND module = 'identity'",
            ("j", jobId));
        await worker.RelayUntilSentAsync(doomed);
        await worker.DrainAsync(QueueNames.Tenancy);
        Assert.Equal("running", await ModuleStatusAsync(jobId, "identity"));
        Assert.True(await CountAsync("identity.memberships", doomed) > 0);

        // Lease expired: the next delivery reclaims the row and finishes the purge.
        await Sql.ExecuteAsync(Admin,
            "UPDATE tenancy.tenant_deletion_module_status SET lease_until = now() - interval '1 second' WHERE job_id = @j AND module = 'identity'",
            ("j", jobId));
        await worker.EnqueuePurgeTaskAsync(doomed, jobId, "identity");
        await worker.DrainAsync(QueueNames.Tenancy);

        Assert.Equal("done", await ModuleStatusAsync(jobId, "identity"));
        Assert.Equal(0L, await CountAsync("identity.memberships", doomed));
        await worker.RunSupervisorAsync();
        Assert.Equal("deleted", await StatusAsync(doomed));
    }

    [Fact]
    public async Task Tenant_inside_its_grace_period_is_not_touched()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(Admin);
        await SeedTenantDataAsync(tenant, await CreateUserAsync());
        await RequestDeletionAsync(tenant, DateTimeOffset.UtcNow.AddDays(-29));

        await worker.RunSupervisorAsync();

        Assert.Equal("pending_deletion", await StatusAsync(tenant));
        Assert.Equal(0L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM tenancy.tenant_deletion_jobs WHERE tenant_id = @t", ("t", tenant)));
        Assert.True(await CountAsync("tenancy.locations", tenant) > 0);

        // Leave the database clean for the other worker tests.
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET status = 'active', deletion_requested_at = NULL WHERE id = @t", ("t", tenant));
    }

    private static readonly string[] TenantTables =
    [
        "tenancy.locations", "identity.memberships", "identity.membership_roles", "identity.membership_locations", "audit.audit_events",
    ];

    private async Task SeedTenantDataAsync(Guid tenant, params Guid[] users)
    {
        var location = Guid.CreateVersion7();
        await Sql.ExecuteAsync(Admin,
            "INSERT INTO tenancy.locations (tenant_id, id, slug, name, timezone, currency, status) VALUES (@t, @l, 'main', 'Main', 'America/New_York', 'USD', 'active')",
            ("t", tenant), ("l", location));

        var customRole = Guid.CreateVersion7();
        await Sql.ExecuteAsync(Admin, """
            INSERT INTO identity.roles (id, tenant_id, key, name) VALUES (@r, @t, 'host', 'Host');
            INSERT INTO identity.role_permissions (role_id, permission_key) VALUES (@r, 'item.sold_out');
            """, ("r", customRole), ("t", tenant));

        foreach (var user in users)
        {
            var membership = Guid.CreateVersion7();
            await Sql.ExecuteAsync(Admin, """
                INSERT INTO identity.memberships (tenant_id, id, user_id, status) VALUES (@t, @m, @u, 'active');
                INSERT INTO identity.membership_roles (tenant_id, membership_id, role_id) VALUES (@t, @m, @owner), (@t, @m, @r);
                INSERT INTO identity.membership_locations (tenant_id, membership_id, location_id) VALUES (@t, @m, @l);
                """, ("t", tenant), ("m", membership), ("u", user), ("owner", OwnerRole), ("r", customRole), ("l", location));
        }

        await Sql.ExecuteAsync(Admin,
            "INSERT INTO audit.audit_events (id, tenant_id, actor_type, action) VALUES (@id, @t, 'system', 'test.seeded')",
            ("id", Guid.CreateVersion7()), ("t", tenant));
    }

    private async Task<Guid> CreateUserAsync()
    {
        var id = Guid.CreateVersion7();
        await Sql.ExecuteAsync(Admin, """
            INSERT INTO identity.users (id, idp_issuer, idp_subject, email, display_name, status, email_verified_at)
            VALUES (@id, 'https://test.idp', @sub, @email, 'Test user', 'active', now())
            """, ("id", id), ("sub", id.ToString()), ("email", $"{id:N}@example.test"));
        return id;
    }

    private Task RequestDeletionAsync(Guid tenant, DateTimeOffset requestedAt) =>
        Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET status = 'pending_deletion', deletion_requested_at = @at WHERE id = @t",
            ("t", tenant), ("at", requestedAt));

    private Task<string> StatusAsync(Guid tenant) =>
        Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenants WHERE id = @t", ("t", tenant));

    private Task<string> ModuleStatusAsync(Guid job, string module) =>
        Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenant_deletion_module_status WHERE job_id = @j AND module = @m", ("j", job), ("m", module));

    private Task<long> CountAsync(string table, Guid tenant) =>
        Sql.ScalarAsync<long>(Admin, $"SELECT count(*) FROM {table} WHERE tenant_id = @t", ("t", tenant));

    private Task<bool> UserExistsAsync(Guid user) =>
        Sql.ScalarAsync<bool>(Admin, "SELECT EXISTS (SELECT 1 FROM identity.users WHERE id = @u)", ("u", user));
}

internal static class PurgeTaskExtensions
{
    /// <summary>Writes a purge task to the tenancy outbox as the platform role (as the supervisor does) and relays it.</summary>
    public static async Task EnqueuePurgeTaskAsync(this WorkerHarness worker, Guid tenant, Guid jobId, string module)
    {
        var platform = worker.Services.GetService(typeof(MenuX.Infrastructure.Persistence.PlatformDataSource)) as MenuX.Infrastructure.Persistence.PlatformDataSource;
        var (connection, transaction) = await platform!.BeginAsync();
        await using (connection)
        await using (transaction)
        {
            await OutboxWriter.WriteAsync(connection, transaction, TenancyOutbox.Schema,
                new OutboundMessage(QueueNames.Tenancy, TenantDeletionSupervisor.PurgeModuleMessageType, tenant, new PurgeModuleTask(jobId, module)), TestContext.Current.CancellationToken);
            await transaction.CommitAsync();
        }

        await worker.RelayUntilSentAsync(tenant);
    }
}
