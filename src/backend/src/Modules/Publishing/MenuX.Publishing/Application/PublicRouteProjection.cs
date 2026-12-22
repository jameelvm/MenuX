using System.Globalization;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

/// <summary>
/// Writes one public QR or route file from its authoritative item (slice 6e, doc 04 §4.2). Idempotent and order-free:
/// it always writes the item's current state and then clears the pending mark only if the item still has the revision it
/// wrote. If the item changed meanwhile, the message fails and is retried, so a slower, older write is always
/// overwritten by a newer one. Runs for any tenant status: a suspended business keeps its files (they point to the
/// manifest, which the takedown made unavailable, D5-14); a business being or already deleted gets none, and a write
/// that lands after its purge is removed again.
/// </summary>
internal sealed partial class PublicRouteProjectionHandler(
    PublishingStore store, PublicRouteStorage storage, ITenancyApi tenancy, ILogger<PublicRouteProjectionHandler> logger) : IMessageHandler
{
    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var projection = message.Read<PublicRouteProjectMessage>();
        if (PublishingStore.KeyOf(projection) is not { } key)
        {
            LogMalformed(logger, projection.Kind);
            return;
        }

        var file = FileKey(key);
        if (await IsTenantGoneAsync(cancellationToken).ConfigureAwait(false))
        {
            await storage.RemoveAsync(file, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (await store.GetPublicRouteItemAsync(key, cancellationToken).ConfigureAwait(false) is not { } item)
        {
            return; // purged, or never written for this tenant
        }

        var revision = long.Parse(item["revision"].N, CultureInfo.InvariantCulture);
        await storage.PutAsync(file, Content(key, item), cancellationToken).ConfigureAwait(false);
        if (await IsTenantGoneAsync(cancellationToken).ConfigureAwait(false))
        {
            await storage.RemoveAsync(file, cancellationToken).ConfigureAwait(false); // the purge may have run while this wrote
            return;
        }

        if (!await store.TryCompleteProjectionAsync(key, revision, cancellationToken).ConfigureAwait(false)
            && await store.GetPublicRouteItemAsync(key, cancellationToken).ConfigureAwait(false) is not null)
        {
            // Changed while this wrote: write again from the newer state (SQS retry), so this older file never stays.
            throw new PublishRetryException($"The public file {file} was written from revision {revision}, which is no longer current.");
        }
    }

    private byte[] Content(DynamoItemKey key, Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue> item) =>
        PublishingStore.ProjectionOf(key).Kind == PublishingStore.ProjectQr
            ? PublicRouteStorage.QrContent(store.TenantId, PublishingStore.ToQrCode(item))
            : PublicRouteStorage.RouteContent(store.TenantId, new PublicRoute(
                Guid.Parse(item["locationId"].S, CultureInfo.InvariantCulture), item["tenantSlug"].S, item["locationSlug"].S,
                long.Parse(item["revision"].N, CultureInfo.InvariantCulture)));

    /// <summary>The S3 key of a QR or route item's file.</summary>
    public static string FileKey(DynamoItemKey key)
    {
        var (kind, value) = PublishingStore.ProjectionOf(key);
        return kind == PublishingStore.ProjectQr
            ? PublicRouteStorage.QrKey(value)
            : PublicRouteStorage.RouteKey(value.Split('/')[0], value.Split('/')[1]);
    }

    private async Task<bool> IsTenantGoneAsync(CancellationToken ct) =>
        await tenancy.GetTenantStatusAsync(store.TenantId, ct).ConfigureAwait(false) is not { IsDeletingOrDeleted: false };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Malformed public route message ({Kind}) acknowledged")]
    private static partial void LogMalformed(ILogger logger, string kind);
}
