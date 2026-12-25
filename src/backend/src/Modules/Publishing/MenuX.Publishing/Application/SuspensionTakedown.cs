using Amazon.S3;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Tenancy;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Application;

/// <summary>
/// Suspension takedown, steps 1–2 (doc 04 §4.1; D5-13, D5-17): every <c>tenancy.tenant_status_changed</c> event
/// — status changes from the trigger and re-check requests — marks every location's <c>MANIFEST</c> dirty, for any
/// tenant status (a suspension must be handled for a suspended tenant). No inbox: marking only causes a rebuild, so
/// delayed, duplicate and out-of-order events are harmless. Reads nothing from the event but the tenant: the
/// locations come from PostgreSQL (authoritative). The builder writes the "unavailable" manifest.
/// </summary>
internal sealed partial class TenantStatusChangedHandler(
    PublishingStore store, ITenancyApi tenancy, TimeProvider clock, ILogger<TenantStatusChangedHandler> logger) : IMessageHandler
{
    public const string MarkReason = "tenant_status_changed";

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var tenantId = message.TenantId ?? throw new InvalidOperationException("A tenant status event needs a tenant.");
        var marked = await SuspensionTakedown.MarkTenantAsync(store, tenancy, tenantId, MarkReason, clock, cancellationToken).ConfigureAwait(false);
        LogMarked(logger, tenantId, marked);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId} status changed: {Count} manifest(s) marked dirty")]
    private static partial void LogMarked(ILogger logger, Guid tenantId, int count);
}

/// <summary>Shared marking for the takedown handler and the reconciler.</summary>
internal static class SuspensionTakedown
{
    /// <summary>
    /// Marks every location of the tenant dirty; nothing for a tenant being or already deleted (the purge removes
    /// its data, and a marking must not re-create items after it). Returns the number of locations marked.
    /// </summary>
    public static async Task<int> MarkTenantAsync(
        PublishingStore store, ITenancyApi tenancy, Guid tenantId, string reason, TimeProvider clock, CancellationToken ct,
        Func<ManifestState?, bool>? only = null)
    {
        var marked = 0;
        foreach (var location in await tenancy.ListTenantLocationIdsAsync(tenantId, ct).ConfigureAwait(false))
        {
            if (only is not null && !only(await store.GetManifestAsync(location, ct).ConfigureAwait(false)))
            {
                continue;
            }

            // Read again for each location: marking creates the item if needed, so it must not outlive the purge.
            if (await tenancy.GetTenantStatusAsync(tenantId, ct).ConfigureAwait(false) is not { IsDeletingOrDeleted: false })
            {
                return marked;
            }

            await store.MarkManifestDirtyAsync(location, reason, clock.GetUtcNow(), ct).ConfigureAwait(false);
            marked++;
        }

        return marked;
    }

    /// <summary>
    /// Enqueues a new build message for every location of the tenant that is stuck (see
    /// <see cref="PublishingStore.TryRequeueStuckManifestAsync"/>); nothing for a tenant being or already deleted.
    /// Returns the number of locations retried.
    /// </summary>
    public static async Task<int> RetryStuckAsync(
        PublishingStore store, ITenancyApi tenancy, Guid tenantId, TimeSpan stuckAfter, TimeProvider clock, CancellationToken ct)
    {
        var retried = 0;
        foreach (var location in await tenancy.ListTenantLocationIdsAsync(tenantId, ct).ConfigureAwait(false))
        {
            if (await store.GetManifestAsync(location, ct).ConfigureAwait(false) is not { Dirty: true })
            {
                continue;
            }

            // Read again for each location, as above: no new outbox record once the purge may run.
            if (await tenancy.GetTenantStatusAsync(tenantId, ct).ConfigureAwait(false) is not { IsDeletingOrDeleted: false })
            {
                return retried;
            }

            var now = clock.GetUtcNow();
            if (await store.TryRequeueStuckManifestAsync(location, now, now - stuckAfter, ct).ConfigureAwait(false))
            {
                retried++;
            }
        }

        return retried;
    }
}

/// <summary>
/// Suspension takedown, step 5 — the reconciler (doc 04 §4.1; D5-18). For every tenant that isn't active or whose
/// status changed in the last <see cref="Window"/>: a <b>missed event</b> — marks each location whose
/// <c>MANIFEST.builtStatusVersion</c> is missing or older than the tenant's <c>status_version</c>, unless it is
/// already dirty; and a <b>failed build</b> — enqueues a new message for each location dirty for longer than
/// <see cref="StuckAfter"/> without a working builder (its message ended in the DLQ). Idempotent; it never writes a
/// manifest itself. Run on demand in slice 5c; the five-minute scheduled sweep must be
/// delivered and verified before the production pilot (D5-18).
/// </summary>
public sealed partial class TakedownReconciler(IServiceScopeFactory scopes, TimeProvider clock, ILogger<TakedownReconciler> logger)
{
    public const string MarkReason = "takedown_reconciler";

    /// <summary>[A] How long after a status change an active tenant is still checked (doc 04 §4.1 step 5).</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    /// <summary>
    /// [A] How long a location may stay dirty without a working builder before it is retried (doc 04 §4.1 step 5):
    /// longer than the normal SQS retries, after which its message is in the DLQ.
    /// </summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(15);

    /// <summary>
    /// One sweep; returns the number of locations marked or retried. <paramref name="includeTenant"/> limits the sweep (tests
    /// sharing one database); production sweeps every listed tenant.
    /// </summary>
    public async Task<int> RunOnceAsync(Func<Guid, bool>? includeTenant = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<TenantStatusSnapshot> tenants;
        var listing = scopes.CreateAsyncScope();
        await using (listing.ConfigureAwait(false))
        {
            tenants = await listing.ServiceProvider.GetRequiredService<ITenancyApi>()
                .ListTenantsForTakedownAsync(clock.GetUtcNow() - Window, cancellationToken).ConfigureAwait(false);
        }

        var marked = 0;
        var retried = 0;
        foreach (var tenant in tenants.Where(t => includeTenant?.Invoke(t.TenantId) != false))
        {
            var scope = PlatformTenantScope.Create(scopes, tenant.TenantId); // a tenant ID from the registry, never a payload
            await using (scope.ConfigureAwait(false))
            {
                var services = scope.ServiceProvider;
                var store = services.GetRequiredService<PublishingStore>();
                var tenancy = services.GetRequiredService<ITenancyApi>();
                retried += await SuspensionTakedown.RetryStuckAsync(store, tenancy, tenant.TenantId, StuckAfter, clock, cancellationToken).ConfigureAwait(false);
                marked += await SuspensionTakedown.MarkTenantAsync(
                    store, tenancy, tenant.TenantId, MarkReason, clock, cancellationToken,
                    only: manifest => manifest is null || (!manifest.Dirty && (manifest.BuiltStatusVersion is null || manifest.BuiltStatusVersion < tenant.StatusVersion)))
                    .ConfigureAwait(false);
            }
        }

        LogSwept(logger, tenants.Count, marked, retried);
        return marked + retried;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Takedown reconciler: {Tenants} tenant(s) checked, {Marked} manifest(s) marked dirty, {Retried} stuck build(s) retried")]
    private static partial void LogSwept(ILogger logger, int tenants, int marked, int retried);
}

/// <summary>
/// Tenant purge for Publishing (doc 07 §7.3; TI-11): first every object version under <c>data/t/{tenantId}/</c>
/// in the public data bucket (snapshots and manifests), then the table items through TenantIndex. One batch per call.
/// </summary>
internal sealed class PublishingTenantPurge(IAmazonS3 s3, IOptions<S3Options> s3Options, IServiceScopeFactory scopes) : ITenantDataPurge
{
    public string ModuleKey => PublishingModule.PurgeModuleKey;

    public bool RunsFirst => true;

    public async Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var objects = await S3PrefixPurge.PurgeOnceAsync(
            s3, s3Options.Value.BucketName(PublishingTable.PublicDataBucket), SnapshotStorage.TenantPrefix(tenantId), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (objects > 0)
        {
            return objects;
        }

        // QR and route files live outside the tenant prefix (doc 07 §7.3 step 1): deleted by the item keys, before the items.
        // The QR code registry keeps the codes' hashes (D6-22): they are never issued again.
        var files = await PurgeRouteFilesOnceAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return files > 0
            ? files
            : await DynamoTenantPurge.PurgeTableOnceAsync(scopes, PublishingTable.Name, tenantId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<long> PurgeRouteFilesOnceAsync(Guid tenantId, CancellationToken ct)
    {
        var scope = PlatformTenantScope.Create(scopes, tenantId);
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<PublishingStore>();
            var storage = new PublicRouteStorage(s3, s3Options);
            long deleted = 0;
            foreach (var key in await store.ListPublicRouteKeysForPurgeAsync(ct).ConfigureAwait(false))
            {
                deleted += await storage.RemoveOnceAsync(PublicRouteProjectionHandler.FileKey(key), ct).ConfigureAwait(false);
            }

            return deleted;
        }
    }
}
