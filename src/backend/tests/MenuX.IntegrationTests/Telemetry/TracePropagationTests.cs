using System.Diagnostics;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Telemetry;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Worker;
using MenuX.Tenancy.Deletion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;

namespace MenuX.IntegrationTests.Telemetry;

/// <summary>
/// One trace from the producer through the outbox, the relay and SQS into the consumer and its handler,
/// and tenantId/correlationId on the handler's log lines (NFR-OPS-03, doc 06 §5.1).
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed partial class TracePropagationTests(PostgresFixture db, LocalStackFixture localStack)
{
    private const string TracedEvent = "test.traced";
    private static readonly ActivitySource TestSource = new("MenuX.Tests");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Trace_context_flows_from_the_producer_through_outbox_relay_and_SQS_into_the_handler()
    {
        var capture = new TelemetryCapture();
        var observed = new ObservedHandlerContext();
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, services =>
        {
            capture.Register(services);
            services.ConfigureOpenTelemetryTracerProvider(b => b.AddSource(TestSource.Name));
            services.AddSingleton(observed);
            services.AddMessageHandler<TracedHandler>(QueueNames.Events, TracedEvent, inboxSchema: TenancyOutbox.Schema);
        });
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);

        // The "request": a parent span around the state change + outbox write.
        ActivityTraceId traceId;
        Guid messageId;
        using (var request = TestSource.StartActivity("POST /api/something", ActivityKind.Server))
        {
            Assert.NotNull(request);
            traceId = request.TraceId;
            messageId = await worker.EnqueueAsync(tenant, new OutboundMessage(QueueNames.Events, TracedEvent, tenant, new { tenantId = tenant }));
        }

        // The outbox row carries the producer span's W3C context.
        var traceParent = await Sql.ScalarAsync<string>(db.AdminConnectionString,
            "SELECT trace_parent FROM tenancy.outbox WHERE id = @id", ("id", messageId));
        Assert.StartsWith($"00-{traceId.ToHexString()}-", traceParent, StringComparison.Ordinal);

        await RelayUntilSentAsync(worker, "id = @id", ("id", messageId));

        // The SQS message carries it as an attribute.
        var url = await worker.QueueUrlAsync(QueueNames.Events);
        var peeked = Assert.Single(await worker.PeekAsync(url), m => m.MessageAttributes[MessageAttributes.MessageId].StringValue == messageId.ToString());
        Assert.Equal(traceParent, peeked.MessageAttributes[TracePropagation.TraceParent].StringValue);

        await worker.DrainAsync(QueueNames.Events);

        // Producer → consumer → handler share one trace, with the right parent/child links.
        var spans = capture.Trace(traceId);
        var producer = Assert.Single(spans, s => s.Name == "events publish");
        var consumer = Assert.Single(spans, s => s.Name == "events process" && s.Tag(MenuXTelemetry.Keys.MessagingMessageId) == messageId.ToString());
        var handler = Assert.Single(spans, s => s.Name == $"handle {nameof(TracedHandler)}" && s.ParentSpanId == consumer.SpanId);

        Assert.Equal(ActivityKind.Producer, producer.Kind);
        Assert.Equal(ActivityKind.Consumer, consumer.Kind);
        Assert.Equal(producer.SpanId, consumer.ParentSpanId);
        Assert.Equal(tenant.ToString(), consumer.Tag(MenuXTelemetry.Keys.TenantId));
        Assert.Equal("success", consumer.Tag(MenuXTelemetry.Keys.Outcome));
        Assert.Equal("success", handler.Tag(MenuXTelemetry.Keys.Outcome));

        // Database work inside the handler (the inbox insert) is part of the same trace.
        Assert.Contains(spans, s => s.Source == "Npgsql" && s.ParentSpanId == handler.SpanId);

        // The handler itself ran inside that trace, and its log line has tenantId + correlationId.
        Assert.Equal(traceId, observed.TraceId);
        var log = Assert.Single(capture.Logs, l => l.FormattedMessage?.Contains("Traced handler ran", StringComparison.Ordinal) == true
            && Equals(l.Scope(MenuXTelemetry.Keys.LogCorrelationId), messageId));
        Assert.Equal(tenant, log.Scope(MenuXTelemetry.Keys.LogTenantId));
        Assert.Equal(traceId, log.TraceId);
    }

    [Fact]
    public async Task Purge_tasks_continue_the_supervisor_trace()
    {
        var capture = new TelemetryCapture();
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, capture.Register);
        var doomed = await Sql.CreateTenantAsync(db.AdminConnectionString);
        await Sql.ExecuteAsync(db.AdminConnectionString,
            "UPDATE tenancy.tenants SET status = 'pending_deletion', deletion_requested_at = now() - interval '31 days' WHERE id = @t",
            ("t", doomed));

        await worker.RunSupervisorAsync();
        await RelayUntilSentAsync(worker, "tenant_id = @t", ("t", doomed));
        await worker.DrainAsync(QueueNames.Tenancy);
        await worker.RunSupervisorAsync();

        var supervisor = capture.Spans.First(s => s.Name == "tenant deletion supervisor"
            && capture.Trace(s.TraceId).Any(x => x.Name == "tenancy publish" && x.Tag(MenuXTelemetry.Keys.TenantId) == doomed.ToString()));
        var trace = capture.Trace(supervisor.TraceId);
        Assert.Equal(7, trace.Count(s => s.Name == "tenancy process" && s.Tag(MenuXTelemetry.Keys.TenantId) == doomed.ToString())); // tenancy, identity, catalog, menus, publishing, media, audit
        Assert.Contains(trace, s => s.Name == "purge identity" && s.Tag(MenuXTelemetry.Keys.Module) == "identity");
        Assert.Contains(trace, s => s.Name == "purge catalog" && s.Tag(MenuXTelemetry.Keys.Module) == "catalog");
        Assert.Contains(trace, s => s.Name == "purge menus" && s.Tag(MenuXTelemetry.Keys.Module) == "menus");
    }

    /// <summary>
    /// Relays until this test's outbox rows are sent. The outbox is shared: rows other tests leave unsent (every
    /// new tenant writes one, migration 0005) come first, and one pass sends at most 100 rows.
    /// </summary>
    private async Task RelayUntilSentAsync(WorkerHarness worker, string filter, (string Name, object Value) parameter)
    {
        for (var pass = 0; pass < 50; pass++)
        {
            await worker.RelayAsync();
            if (await Sql.ScalarAsync<long>(db.AdminConnectionString,
                $"SELECT count(*) FROM tenancy.outbox WHERE published_at IS NULL AND {filter}", parameter) == 0)
            {
                return;
            }
        }

        Assert.Fail($"Outbox rows ({filter}) still unsent after 50 relay passes.");
    }

    public sealed class ObservedHandlerContext
    {
        public ActivityTraceId TraceId { get; set; }
    }

    private sealed partial class TracedHandler(ObservedHandlerContext observed, ITenantContext tenant, ILogger<TracedHandler> logger) : IMessageHandler
    {
        public Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
        {
            observed.TraceId = Activity.Current?.TraceId ?? default;
            LogRan(logger, tenant.TenantId);
            return Task.CompletedTask;
        }

        [LoggerMessage(Level = LogLevel.Information, Message = "Traced handler ran for tenant {TenantContextId}")]
        private static partial void LogRan(ILogger logger, Guid? tenantContextId);
    }
}
