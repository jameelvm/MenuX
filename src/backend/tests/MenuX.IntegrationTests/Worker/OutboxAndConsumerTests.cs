using System.Collections.Concurrent;
using Amazon.SQS.Model;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Tenancy;
using MenuX.Tenancy.Deletion;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MenuX.IntegrationTests.Worker;

/// <summary>
/// Transactional outbox → relay → SQS → consumer (ADR-18 §3–§8). Part of protected group 4 (doc 10
/// §12.2): duplicate and redelivered messages, crash between commit and send.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class OutboxAndConsumerTests(PostgresFixture db, LocalStackFixture localStack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string TestEvent = "test.recorded";
    private const string FailingJob = "test.always_fails";

    [Fact]
    public async Task Outbox_row_commits_with_the_state_change_and_disappears_with_a_rollback()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var baseline = await CountAsync("tenancy.outbox", tenant); // the new tenant's status event (D5-7)

        // Rolled back: the location insert and the outbox row both vanish.
        await using (var scope = worker.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
            var (connection, transaction) = scope.ServiceProvider.GetRequiredService<PostgresUnitOfWork>().GetOrStart();
            await InsertLocationAsync(connection, transaction, tenant);
            await scope.ServiceProvider.GetRequiredService<IOutbox>().EnqueueAsync(TenancyOutbox.Schema, Event(tenant), Ct);
            // disposed without commit
        }

        Assert.Equal(baseline, await CountAsync("tenancy.outbox", tenant));
        Assert.Equal(0L, await CountAsync("tenancy.locations", tenant));

        // Committed: both are there.
        await using (var scope = worker.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
            var uow = scope.ServiceProvider.GetRequiredService<PostgresUnitOfWork>();
            var (connection, transaction) = uow.GetOrStart();
            await InsertLocationAsync(connection, transaction, tenant);
            await scope.ServiceProvider.GetRequiredService<IOutbox>().EnqueueAsync(TenancyOutbox.Schema, Event(tenant), Ct);
            await uow.CommitAsync(Ct);
        }

        Assert.Equal(baseline + 1, await CountAsync("tenancy.outbox", tenant));
        Assert.Equal(1L, await CountAsync("tenancy.locations", tenant));
    }

    [Fact]
    public async Task Application_role_cannot_read_the_outbox_or_write_rows_for_another_tenant()
    {
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var other = await Sql.CreateTenantAsync(db.AdminConnectionString);

        await using var connection = new NpgsqlConnection(db.App());
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await TenantSession.ApplyAsync(connection, transaction, new TenantContextValues(tenant, null), Ct);

        var read = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var select = new NpgsqlCommand("SELECT count(*) FROM tenancy.outbox", connection, transaction);
            await select.ExecuteScalarAsync(Ct);
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, read.SqlState);
        await transaction.RollbackAsync(Ct);

        await using var second = await connection.BeginTransactionAsync(Ct);
        await TenantSession.ApplyAsync(connection, second, new TenantContextValues(tenant, null), Ct);
        var write = await Assert.ThrowsAsync<PostgresException>(() =>
            OutboxWriter.WriteAsync(connection, second, TenancyOutbox.Schema, Event(other), Ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, write.SqlState); // RLS WITH CHECK violation
    }

    [Fact]
    public async Task Committed_rows_are_sent_on_the_next_relay_pass_and_marked_sent()
    {
        // "Crash between commit and send": the rows are committed while no relay runs; the next pass sends them.
        var log = new HandlerLog();
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, s => AddTestHandlers(s, log));
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var first = await worker.EnqueueAsync(tenant, Event(tenant));
        var second = await worker.EnqueueAsync(tenant, Event(tenant));

        Assert.True(await worker.RelayUntilSentAsync(tenant) >= 2);
        Assert.Equal(0L, await Sql.ScalarAsync<long>(db.AdminConnectionString,
            "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t AND published_at IS NULL", ("t", tenant)));

        await worker.DrainAsync(QueueNames.Events);
        Assert.Equal(1, log.Count(first));
        Assert.Equal(1, log.Count(second));
        Assert.Equal(tenant, log.TenantOf(first));
    }

    [Fact]
    public async Task Duplicate_delivery_runs_an_inbox_handler_once()
    {
        var log = new HandlerLog();
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, s => AddTestHandlers(s, log));
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var url = await worker.QueueUrlAsync(QueueNames.Events);
        var messageId = Guid.CreateVersion7();

        // The same outbox record sent twice (e.g. the relay crashed after sending, before marking it sent).
        for (var i = 0; i < 2; i++)
        {
            await worker.Sqs.SendMessageAsync(new SendMessageRequest
            {
                QueueUrl = url,
                MessageBody = "{}",
                MessageAttributes = Attributes(TestEvent, messageId, tenant),
            }, Ct);
        }

        await worker.DrainAsync(QueueNames.Events);
        Assert.Equal(1, log.Count(messageId));
        Assert.Equal(1L, await Sql.ScalarAsync<long>(db.AdminConnectionString,
            "SELECT count(*) FROM tenancy.inbox WHERE message_id = @m", ("m", messageId)));
    }

    [Fact]
    public async Task Messages_for_a_non_active_tenant_are_acknowledged_without_running_the_handler()
    {
        var log = new HandlerLog();
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, s => AddTestHandlers(s, log));
        var suspended = await Sql.CreateTenantAsync(db.AdminConnectionString, "suspended");
        var url = await worker.QueueUrlAsync(QueueNames.Events);
        var messageId = Guid.CreateVersion7();
        await worker.Sqs.SendMessageAsync(new SendMessageRequest
        {
            QueueUrl = url, MessageBody = "{}", MessageAttributes = Attributes(TestEvent, messageId, suspended),
        }, Ct);

        // The queue is shared with other tests: check this message, not queue-wide counts.
        Assert.True(await worker.DrainAsync(QueueNames.Events) >= 1);
        Assert.Equal(0, log.Count(messageId));
        Assert.False(await worker.ContainsAsync(url, messageId)); // acknowledged
        Assert.False(await worker.ContainsAsync(await worker.DeadLetterUrlAsync(QueueNames.Events), messageId));
    }

    [Fact]
    public async Task Event_without_subscribers_is_acknowledged()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var url = await worker.QueueUrlAsync(QueueNames.Events);
        var messageId = Guid.CreateVersion7();
        await worker.Sqs.SendMessageAsync(new SendMessageRequest
        {
            QueueUrl = url, MessageBody = "{}", MessageAttributes = Attributes("nobody.listens", messageId, tenant),
        }, Ct);

        Assert.True(await worker.DrainAsync(QueueNames.Events) >= 1);
        Assert.False(await worker.ContainsAsync(url, messageId)); // acknowledged
        Assert.False(await worker.ContainsAsync(await worker.DeadLetterUrlAsync(QueueNames.Events), messageId));
    }

    [Fact]
    public async Task Failing_job_is_retried_and_lands_in_the_DLQ_after_five_receives()
    {
        var log = new HandlerLog();
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, s => AddTestHandlers(s, log));
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        var messageId = await worker.EnqueueAsync(tenant, new OutboundMessage(QueueNames.Publishing, FailingJob, tenant, new { attempt = 1 }));
        await worker.RelayUntilSentAsync(tenant);

        for (var i = 0; i < 10; i++)
        {
            await worker.PollAsync(QueueNames.Publishing); // retry delay is 0 s in tests
        }

        Assert.Equal(5, log.Count(messageId));
        Assert.True(await worker.ContainsAsync(await worker.DeadLetterUrlAsync(QueueNames.Publishing), messageId));
        Assert.False(await worker.ContainsAsync(await worker.QueueUrlAsync(QueueNames.Publishing), messageId));
    }

    private static OutboundMessage Event(Guid tenant) => new(QueueNames.Events, TestEvent, tenant, new { tenantId = tenant });

    private static Dictionary<string, MessageAttributeValue> Attributes(string type, Guid messageId, Guid tenant) => new()
    {
        [MessageAttributes.Type] = new() { DataType = "String", StringValue = type },
        [MessageAttributes.MessageId] = new() { DataType = "String", StringValue = messageId.ToString() },
        [MessageAttributes.TenantId] = new() { DataType = "String", StringValue = tenant.ToString() },
    };

    private static void AddTestHandlers(IServiceCollection services, HandlerLog log)
    {
        services.AddSingleton(log);
        services.AddMessageHandler<RecordingHandler>(QueueNames.Events, TestEvent, inboxSchema: TenancyOutbox.Schema);
        services.AddMessageHandler<FailingHandler>(QueueNames.Publishing, FailingJob);
    }

    private static async Task InsertLocationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenant)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO tenancy.locations (tenant_id, id, slug, name, timezone, currency, status) VALUES (@t, @id, 'main', 'Main', 'America/New_York', 'USD', 'active')",
            connection, transaction);
        command.Parameters.AddWithValue("t", tenant);
        command.Parameters.AddWithValue("id", Guid.CreateVersion7());
        await command.ExecuteNonQueryAsync(Ct);
    }

    private Task<long> CountAsync(string table, Guid tenant) =>
        Sql.ScalarAsync<long>(db.AdminConnectionString, $"SELECT count(*) FROM {table} WHERE tenant_id = @t", ("t", tenant));

    public sealed class HandlerLog
    {
        private readonly ConcurrentDictionary<Guid, int> _counts = new();
        private readonly ConcurrentDictionary<Guid, Guid?> _tenants = new();

        public void Record(InboundMessage message, Guid? tenant)
        {
            _counts.AddOrUpdate(message.MessageId, 1, (_, n) => n + 1);
            _tenants[message.MessageId] = tenant;
        }

        public int Count(Guid messageId) => _counts.GetValueOrDefault(messageId);

        public Guid? TenantOf(Guid messageId) => _tenants.GetValueOrDefault(messageId);
    }

    private sealed class RecordingHandler(HandlerLog log, ITenantContext tenant) : IMessageHandler
    {
        public Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
        {
            log.Record(message, tenant.TenantId);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingHandler(HandlerLog log) : IMessageHandler
    {
        public Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
        {
            log.Record(message, null);
            throw new InvalidOperationException("Simulated handler failure.");
        }
    }
}
