using System.Diagnostics;
using System.Globalization;
using Amazon.SQS;
using Amazon.SQS.Model;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Telemetry;
using MenuX.Infrastructure.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Infrastructure.Messaging;

/// <summary>Reads a tenant's lifecycle status for the consumer's tenant gate; implemented by the Tenancy module.</summary>
public interface ITenantStatusReader
{
    /// <summary>The tenant's status (e.g. <c>active</c>), or null if the tenant doesn't exist.</summary>
    Task<string?> GetStatusAsync(Guid tenantId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Receives and processes SQS messages (ADR-18 §5–§8). A message is deleted only after every handler
/// succeeded; on failure it is made visible again after an increasing back-off and, after
/// <see cref="SqsOptions.MaxReceiveCount"/> failed receives, SQS moves it to the queue's DLQ.
/// </summary>
public sealed partial class SqsMessageProcessor(
    IServiceScopeFactory scopes, IAmazonSQS sqs, SqsQueueDirectory queues, MessageHandlerRegistry registry,
    IOptions<SqsOptions> options, ILogger<SqsMessageProcessor> logger)
{
    private const string ReceiveCountAttribute = "ApproximateReceiveCount";

    /// <summary>The SQS limit for a message's visibility timeout (12 hours).</summary>
    private const int MaxVisibilitySeconds = 43_200;

    /// <summary>One long-poll receive on the queue, then processes what arrived; returns the number received.</summary>
    public async Task<int> PollOnceAsync(string queue, int? waitTimeSeconds = null, CancellationToken cancellationToken = default)
    {
        var url = await queues.GetUrlAsync(queue, cancellationToken).ConfigureAwait(false);
        ReceiveMessageResponse response;
        using (TelemetryServiceCollectionExtensions.SuppressPollingSpans()) // idle long polls are not traced
        {
            response = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
            {
                QueueUrl = url,
                MaxNumberOfMessages = options.Value.MaxMessages,
                WaitTimeSeconds = waitTimeSeconds ?? options.Value.WaitTimeSeconds,
                MessageAttributeNames = ["All"],
                MessageSystemAttributeNames = [ReceiveCountAttribute],
            }, cancellationToken).ConfigureAwait(false);
        }

        var messages = response.Messages ?? [];
        foreach (var message in messages)
        {
            await ProcessAsync(queue, url, message, cancellationToken).ConfigureAwait(false);
        }

        return messages.Count;
    }

    private async Task ProcessAsync(string queue, string url, Message message, CancellationToken cancellationToken)
    {
        var receiveCount = message.Attributes is { } attrs && attrs.TryGetValue(ReceiveCountAttribute, out var count)
            ? int.Parse(count, CultureInfo.InvariantCulture)
            : 1;
        var attributes = message.MessageAttributes ?? [];
        string? Attribute(string name) => attributes.TryGetValue(name, out var value) ? value.StringValue : null;

        // Continue the producer's trace (request → outbox → relay → here), carried in the message attributes.
        var parent = TracePropagation.Extract(Attribute(TracePropagation.TraceParent), Attribute(TracePropagation.TraceState));
        using var activity = MenuXTelemetry.Source.StartActivity($"{queue} process", ActivityKind.Consumer, parent);
        activity?.SetTag(MenuXTelemetry.Keys.MessagingSystem, MenuXTelemetry.SqsSystem);
        activity?.SetTag(MenuXTelemetry.Keys.MessagingOperation, "process");
        activity?.SetTag(MenuXTelemetry.Keys.MessagingDestination, queue);
        activity?.SetTag("messaging.message.delivery_count", receiveCount);

        var started = Stopwatch.GetTimestamp();
        var type = Attribute(MessageAttributes.Type) ?? "unknown";
        var outcome = "success";
        try
        {
            var inbound = Parse(queue, message, receiveCount);
            activity?.SetTag(MenuXTelemetry.Keys.MessagingMessageId, inbound.MessageId.ToString());
            activity?.SetTag(MenuXTelemetry.Keys.MessageType, inbound.Type);
            if (inbound.TenantId is Guid tenant)
            {
                activity?.SetTag(MenuXTelemetry.Keys.TenantId, tenant.ToString());
            }

            // Every log line of this message carries tenantId and correlationId (= outbox message ID, doc 06 §5.1).
            using (logger.BeginScope(new Dictionary<string, object?>
            {
                [MenuXTelemetry.Keys.LogTenantId] = inbound.TenantId,
                [MenuXTelemetry.Keys.LogCorrelationId] = inbound.MessageId,
                ["queue"] = queue,
                ["messageType"] = inbound.Type,
            }))
            {
                var handlers = registry.For(queue, inbound.Type);
                if (handlers.Count == 0)
                {
                    if (queue != QueueNames.Events)
                    {
                        // A job without a handler is a defect: let it retry and land in the DLQ for inspection.
                        throw new InvalidOperationException($"No handler for {queue}/{inbound.Type}.");
                    }

                    outcome = "no_subscribers";
                    LogNoSubscribers(logger, inbound.Type, inbound.MessageId);
                }

                foreach (var registration in handlers)
                {
                    var handlerOutcome = await RunHandlerAsync(registration, inbound, cancellationToken).ConfigureAwait(false);
                    if (handlerOutcome != "success")
                    {
                        outcome = handlerOutcome;
                    }
                }

                await sqs.DeleteMessageAsync(url, message.ReceiptHandle, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MessageDeferredException e)
        {
            outcome = "deferred";
            var delay = TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling(e.Delay.TotalSeconds), 0, MaxVisibilitySeconds));
            LogDeferred(logger, queue, message.MessageId, receiveCount, (int)delay.TotalSeconds, e.Message);
            await TryChangeVisibilityAsync(url, message, delay, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Any handler failure leaves the message for a retry (and eventually the DLQ).
        catch (Exception e)
#pragma warning restore CA1031
        {
            outcome = "failed";
            activity.RecordFailure(e);
            var delay = options.Value.RetryDelay(receiveCount);
            LogHandlerFailed(logger, e, queue, message.MessageId, receiveCount, (int)delay.TotalSeconds);
            await TryChangeVisibilityAsync(url, message, delay, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            activity?.SetTag(MenuXTelemetry.Keys.Outcome, outcome);
            var tags = new TagList
            {
                { MenuXTelemetry.Keys.MessagingDestination, queue },
                { MenuXTelemetry.Keys.MessageType, type },
                { MenuXTelemetry.Keys.Outcome, outcome },
            };
            MenuXTelemetry.MessagesProcessed.Add(1, tags);
            MenuXTelemetry.MessageDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tags);
        }
    }

    /// <summary>Runs one handler; returns its outcome (success, dropped_tenant or duplicate). Throws on failure.</summary>
    private async Task<string> RunHandlerAsync(MessageHandlerRegistration registration, InboundMessage message, CancellationToken cancellationToken)
    {
        using var activity = MenuXTelemetry.Source.StartActivity($"handle {registration.HandlerType.Name}");
        activity?.SetTag(MenuXTelemetry.Keys.Handler, registration.HandlerType.Name);
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;

            // Job consumers re-establish the tenant context from the message (doc 09 §2; no user).
            services.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(message.TenantId, null));

            if (registration.TenantRequirement == TenantRequirement.ActiveTenant && message.TenantId is Guid tenantId)
            {
                var status = await services.GetRequiredService<ITenantStatusReader>().GetStatusAsync(tenantId, cancellationToken).ConfigureAwait(false);
                if (status != "active")
                {
                    LogDroppedForTenantStatus(logger, message.Type, message.MessageId, tenantId, status ?? "missing");
                    activity?.SetTag(MenuXTelemetry.Keys.Outcome, "dropped_tenant");
                    return "dropped_tenant";
                }
            }

            var unitOfWork = services.GetRequiredService<PostgresUnitOfWork>();
            if (registration.InboxSchema is { } inbox
                && !await TryRecordInboxAsync(unitOfWork, inbox, message, registration.HandlerType.Name, cancellationToken).ConfigureAwait(false))
            {
                LogDuplicate(logger, message.Type, message.MessageId, registration.HandlerType.Name);
                activity?.SetTag(MenuXTelemetry.Keys.Outcome, "duplicate");
                return "duplicate";
            }

            try
            {
                var handler = (IMessageHandler)services.GetRequiredService(registration.HandlerType);
                await handler.HandleAsync(message, cancellationToken).ConfigureAwait(false);
                await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not MessageDeferredException)
            {
                activity.RecordFailure(e);
                throw;
            }

            activity?.SetTag(MenuXTelemetry.Keys.Outcome, "success");
            return "success";
        }
    }

    /// <summary>Records (message, handler) in the inbox in the handler's transaction; false if it was already processed.</summary>
    private static async Task<bool> TryRecordInboxAsync(
        PostgresUnitOfWork unitOfWork, string schema, InboundMessage message, string handler, CancellationToken cancellationToken)
    {
        var (connection, transaction) = unitOfWork.GetOrStart();
#pragma warning disable CA2100 // Inbox schema validated at registration (MessageHandlerRegistry).
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {schema}.inbox (message_id, handler, tenant_id) VALUES (@id, @handler, @tenant) ON CONFLICT DO NOTHING",
            connection, transaction);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("id", message.MessageId);
        command.Parameters.AddWithValue("handler", handler);
        command.Parameters.AddWithValue("tenant", (object?)message.TenantId ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static InboundMessage Parse(string queue, Message message, int receiveCount)
    {
        var attributes = message.MessageAttributes ?? [];
        string? Get(string name) => attributes.TryGetValue(name, out var value) ? value.StringValue : null;

        var type = Get(MessageAttributes.Type) ?? throw new InvalidOperationException($"Message {message.MessageId} has no type attribute.");
        var id = Guid.TryParse(Get(MessageAttributes.MessageId), out var parsedId)
            ? parsedId
            : throw new InvalidOperationException($"Message {message.MessageId} has no valid messageId attribute.");
        Guid? tenantId = Get(MessageAttributes.TenantId) is { } tenant ? Guid.Parse(tenant) : null;
        return new InboundMessage(id, queue, type, tenantId, message.Body, receiveCount);
    }

    private async Task TryChangeVisibilityAsync(string url, Message message, TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await sqs.ChangeMessageVisibilityAsync(url, message.ReceiptHandle, (int)delay.TotalSeconds, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonSQSException e)
        {
            // The receipt may have expired; the message then reappears after the queue's visibility timeout.
            LogVisibilityChangeFailed(logger, e, message.MessageId);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Event {Type} ({MessageId}) has no subscribers; acknowledged")]
    private static partial void LogNoSubscribers(ILogger logger, string type, Guid messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped {Type} ({MessageId}): tenant {TenantId} is {Status}")]
    private static partial void LogDroppedForTenantStatus(ILogger logger, string type, Guid messageId, Guid tenantId, string status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Skipped duplicate {Type} ({MessageId}) for {Handler}")]
    private static partial void LogDuplicate(ILogger logger, string type, Guid messageId, string handler);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Handling failed on {Queue} for SQS message {SqsMessageId} (receive {ReceiveCount}); retry in {DelaySeconds} s")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string queue, string sqsMessageId, int receiveCount, int delaySeconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deferred SQS message {SqsMessageId} on {Queue} (receive {ReceiveCount}) for {DelaySeconds} s: {Reason}")]
    private static partial void LogDeferred(ILogger logger, string queue, string sqsMessageId, int receiveCount, int delaySeconds, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not change the visibility of SQS message {SqsMessageId}")]
    private static partial void LogVisibilityChangeFailed(ILogger logger, Exception exception, string sqsMessageId);
}

/// <summary>Long-polls every queue that has handlers, one loop per queue.</summary>
public sealed partial class SqsConsumerService(SqsMessageProcessor processor, MessageHandlerRegistry registry, ILogger<SqsConsumerService> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(registry.Queues.Select(queue => ConsumeAsync(queue, stoppingToken)));

    private async Task ConsumeAsync(string queue, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await processor.PollOnceAsync(queue, cancellationToken: stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // Receive failures (e.g. emulator restarting) are retried after a pause.
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogReceiveFailed(logger, e, queue);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Receiving from queue {Queue} failed; retrying")]
    private static partial void LogReceiveFailed(ILogger logger, Exception exception, string queue);
}
