using MenuX.Infrastructure.Messaging;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

/// <summary>
/// Projects <c>tenancy.tenant_status_changed</c> into <c>TENANTGUARD</c> (D5-7). Registered for every tenant
/// status (a suspension or deletion is exactly what it must see).
/// <list type="bullet">
/// <item>[D] The event only says "the status changed": the handler applies the status read fresh from
/// PostgreSQL, whose version is at least the event's. A late event can therefore never move the guard back.</item>
/// <item>Old, duplicate and out-of-order deliveries change nothing (version condition), so no inbox is needed.</item>
/// <item>A database error is thrown, so the message is retried (and dead-lettered after the retry budget).</item>
/// </list>
/// </summary>
public sealed partial class TenantStatusChangedHandler(ITenancyApi tenancy, TenantGuardStore guards, ILogger<TenantStatusChangedHandler> logger) : IMessageHandler
{
    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var received = message.Read<TenantStatusChangedEvent>();
        if (message.TenantId != received.TenantId)
        {
            throw new InvalidOperationException($"Message {message.MessageId}: tenant attribute and payload differ.");
        }

        var current = await tenancy.GetTenantStatusAsync(received.TenantId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            LogTenantMissing(logger, message.MessageId, received.TenantId);
            return;
        }

        var applied = await guards.ApplyAsync(current, cancellationToken).ConfigureAwait(false);
        LogHandled(logger, message.MessageId, received.TenantId, received.StatusVersion, current.Status, current.StatusVersion, applied);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant status event {MessageId} for {TenantId} (version {EventVersion}): current {Status} v{CurrentVersion}, guard updated: {Applied}")]
    private static partial void LogHandled(ILogger logger, Guid messageId, Guid tenantId, long eventVersion, string status, long currentVersion, bool applied);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant status event {MessageId}: tenant {TenantId} doesn't exist; ignored")]
    private static partial void LogTenantMissing(ILogger logger, Guid messageId, Guid tenantId);
}
