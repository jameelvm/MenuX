using System.Diagnostics;
using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using MenuX.Infrastructure.Telemetry;

namespace MenuX.Infrastructure.Messaging;

/// <summary>
/// Sends a follow-up message that becomes visible after a delay. <b>Only for message handlers</b>, and only as the
/// handler's last step: the message being handled is acknowledged after the handler returns, so a crash or a failed
/// send brings it back and the follow-up is sent again (at least once; the follow-up must be idempotent). A state
/// change with an event still goes through the outbox (ADR-18 §3).
/// </summary>
public interface IDelayedMessageSender
{
    Task SendAsync(OutboundMessage message, TimeSpan delay, CancellationToken cancellationToken);
}

/// <summary>SQS <c>DelaySeconds</c> (at most 15 minutes), with the same attributes as the outbox relays.</summary>
internal sealed class SqsDelayedMessageSender(IAmazonSQS sqs, SqsQueueDirectory queues) : IDelayedMessageSender
{
    private const int MaxDelaySeconds = 900;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task SendAsync(OutboundMessage message, TimeSpan delay, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var attributes = new Dictionary<string, MessageAttributeValue>
        {
            [MessageAttributes.Type] = new() { DataType = "String", StringValue = message.Type },
            [MessageAttributes.MessageId] = new() { DataType = "String", StringValue = Guid.CreateVersion7().ToString() },
        };
        if (message.TenantId is Guid tenantId)
        {
            attributes[MessageAttributes.TenantId] = new() { DataType = "String", StringValue = tenantId.ToString() };
        }

        var (traceParent, traceState) = TracePropagation.Inject(Activity.Current?.Context ?? default);
        if (traceParent is not null)
        {
            attributes[TracePropagation.TraceParent] = new() { DataType = "String", StringValue = traceParent };
        }

        if (traceState is { Length: > 0 })
        {
            attributes[TracePropagation.TraceState] = new() { DataType = "String", StringValue = traceState };
        }

        await sqs.SendMessageAsync(new SendMessageRequest
        {
            QueueUrl = await queues.GetUrlAsync(message.Queue, cancellationToken).ConfigureAwait(false),
            MessageBody = JsonSerializer.Serialize(message.Payload, Json),
            DelaySeconds = (int)Math.Clamp(Math.Ceiling(delay.TotalSeconds), 0, MaxDelaySeconds),
            MessageAttributes = attributes,
        }, cancellationToken).ConfigureAwait(false);
    }
}
