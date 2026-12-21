using MenuX.Infrastructure.Messaging;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

/// <summary>
/// A location's status or time zone changed (D5-19 (5), D6-14): its manifest is marked for a rebuild. An inactive
/// location then shows "unavailable"; a reactivated one shows its menus again, with no republish (D6-14: deactivating
/// a location doesn't remove it from menus). Any tenant status; nothing for a tenant being or already deleted, and
/// nothing for a location that isn't the tenant's. Reads only the IDs from the event; no inbox (a duplicate only adds
/// a rebuild).
/// </summary>
internal sealed partial class LocationChangedHandler(
    PublishingStore store, ITenancyApi tenancy, TimeProvider clock, ILogger<LocationChangedHandler> logger) : IMessageHandler
{
    public const string MarkReason = "location_changed";

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var tenantId = message.TenantId ?? throw new InvalidOperationException("A location event needs a tenant.");
        var locationId = message.Read<LocationChangedEvent>().LocationId;
        var state = await tenancy.GetPublicLocationStateAsync(tenantId, locationId, cancellationToken).ConfigureAwait(false);
        if (state is null || state.Tenant.IsDeletingOrDeleted || state.LocationStatus is null)
        {
            LogIgnored(logger, message.MessageId, locationId);
            return;
        }

        await store.MarkManifestDirtyAsync(locationId, MarkReason, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        LogMarked(logger, message.MessageId, locationId);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{MessageId}: location {LocationId} changed; manifest marked for a rebuild")]
    private static partial void LogMarked(ILogger logger, Guid messageId, Guid locationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{MessageId}: location {LocationId} not marked (not the tenant's, or the tenant is being deleted)")]
    private static partial void LogIgnored(ILogger logger, Guid messageId, Guid locationId);
}

/// <summary>
/// The business's market pack, default language or languages changed (D6-14): every manifest lists them, so every
/// location is marked (the takedown's marking: nothing for a tenant being or already deleted).
/// </summary>
internal sealed partial class TenantProfileChangedHandler(
    PublishingStore store, ITenancyApi tenancy, TimeProvider clock, ILogger<TenantProfileChangedHandler> logger) : IMessageHandler
{
    public const string MarkReason = "tenant_profile_changed";

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var tenantId = message.TenantId ?? throw new InvalidOperationException("A tenant profile event needs a tenant.");
        var marked = await SuspensionTakedown.MarkTenantAsync(store, tenancy, tenantId, MarkReason, clock, cancellationToken).ConfigureAwait(false);
        LogMarked(logger, message.MessageId, marked);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{MessageId}: business profile changed; {Count} manifest(s) marked for a rebuild")]
    private static partial void LogMarked(ILogger logger, Guid messageId, int count);
}
