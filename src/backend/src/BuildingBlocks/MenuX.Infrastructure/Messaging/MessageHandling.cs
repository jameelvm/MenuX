using System.Text.Json;

namespace MenuX.Infrastructure.Messaging;

/// <summary>A received SQS message, after the attributes set by the relay have been read.</summary>
public sealed record InboundMessage(Guid MessageId, string Queue, string Type, Guid? TenantId, string Body, int ReceiveCount)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public T Read<T>() =>
        JsonSerializer.Deserialize<T>(Body, Json) ?? throw new InvalidOperationException($"Message {MessageId} has an empty body.");
}

/// <summary>
/// Handles one message type. Handlers are idempotent and never assume ordering (ADR-18 §6): they load the
/// current state and act only if it is still actionable. They run in their own DI scope with the tenant
/// context set from the message; the scope's unit of work is committed when the handler returns.
/// </summary>
public interface IMessageHandler
{
    Task HandleAsync(InboundMessage message, CancellationToken cancellationToken);
}

/// <summary>
/// A handler can't act yet and knows when it can (e.g. another worker's lease ends): the message becomes visible
/// again after <see cref="Delay"/> instead of the general back-off. Not a failure, but each receive still counts
/// towards <see cref="SqsOptions.MaxReceiveCount"/>.
/// </summary>
public sealed class MessageDeferredException : Exception
{
    public MessageDeferredException()
    {
    }

    public MessageDeferredException(string message)
        : base(message)
    {
    }

    public MessageDeferredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public MessageDeferredException(string message, TimeSpan delay)
        : base(message) => Delay = delay;

    public TimeSpan Delay { get; }
}

/// <summary>Which tenants a handler runs for (ADR-18 §8).</summary>
public enum TenantRequirement
{
    /// <summary>Default: messages for non-active tenants are acknowledged and dropped (logged).</summary>
    ActiveTenant,

    /// <summary>
    /// Runs whatever the tenant status: tenant deletion tasks, and handlers that must act on non-active tenants
    /// (the publish job ends FAILED <c>tenant_not_active</c>; the suspension takedown, D5-13). Such a handler checks
    /// the status itself.
    /// </summary>
    AnyStatus,
}

/// <summary>
/// A handler registration. <see cref="InboxSchema"/>: de-duplicate by message ID in
/// <c>&lt;schema&gt;.inbox</c>, in the handler's transaction (events); leave null when the handler is
/// idempotent through conditional state transitions (jobs).
/// </summary>
public sealed record MessageHandlerRegistration(
    string Queue, string MessageType, Type HandlerType, TenantRequirement TenantRequirement = TenantRequirement.ActiveTenant,
    string? InboxSchema = null);

/// <summary>All registered handlers, by queue and message type.</summary>
public sealed class MessageHandlerRegistry
{
    private readonly List<MessageHandlerRegistration> _registrations = [];

    public IReadOnlyList<MessageHandlerRegistration> All => _registrations;

    public IEnumerable<string> Queues => _registrations.Select(r => r.Queue).Distinct(StringComparer.Ordinal);

    public void Add(MessageHandlerRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (!QueueNames.All.Contains(registration.Queue))
        {
            throw new ArgumentException($"Unknown queue '{registration.Queue}'.", nameof(registration));
        }

        if (registration.InboxSchema is not null && !OutboxSchemas.IsValidName(registration.InboxSchema))
        {
            throw new ArgumentException($"Invalid inbox schema '{registration.InboxSchema}'.", nameof(registration));
        }

        // Job queues have exactly one handler per type; the events queue may fan out to several in-process handlers.
        if (registration.Queue != QueueNames.Events
            && _registrations.Any(r => r.Queue == registration.Queue && r.MessageType == registration.MessageType))
        {
            throw new InvalidOperationException($"A handler for {registration.Queue}/{registration.MessageType} is already registered.");
        }

        _registrations.Add(registration);
    }

    public IReadOnlyList<MessageHandlerRegistration> For(string queue, string messageType) =>
        [.. _registrations.Where(r => r.Queue == queue && r.MessageType == messageType)];
}
