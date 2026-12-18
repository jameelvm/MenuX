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
/// locations come from PostgreSQL (authoritative). The builder (slice 5d) writes the "unavailable" manifest.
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
        var status = await tenancy.GetTenantStatusAsync(tenantId, ct).ConfigureAwait(false);
        if (status is null || status.Status is TenantStatuses.Deleting or TenantStatuses.Deleted)
        {
            return 0;
        }

        var marked = 0;
        foreach (var location in await tenancy.ListTenantLocationIdsAsync(tenantId, ct).ConfigureAwait(false))
        {
            if (only is not null && !only(await store.GetManifestAsync(location, ct).ConfigureAwait(false)))
            {
                continue;
            }

            await store.MarkManifestDirtyAsync(location, reason, clock.GetUtcNow(), ct).ConfigureAwait(false);
            marked++;
        }

        return marked;
    }
}

/// <summary>
/// Suspension takedown, step 5 — the reconciler for missed events (doc 04 §4.1; D5-18). For every tenant that isn't
/// active or whose status changed in the last <see cref="Window"/>, marks each location whose
/// <c>MANIFEST.builtStatusVersion</c> is missing or older than the tenant's <c>status_version</c>, unless it is
/// already dirty. Idempotent; it only marks. Run on demand in slice 5c; the five-minute scheduled sweep must be
/// delivered and verified before the production pilot (D5-18).
/// </summary>
public sealed partial class TakedownReconciler(IServiceScopeFactory scopes, TimeProvider clock, ILogger<TakedownReconciler> logger)
{
    public const string MarkReason = "takedown_reconciler";

    /// <summary>[A] How long after a status change an active tenant is still checked (doc 04 §4.1 step 5).</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    /// <summary>
    /// One sweep; returns the number of locations marked. <paramref name="includeTenant"/> limits the sweep (tests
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
        foreach (var tenant in tenants.Where(t => includeTenant?.Invoke(t.TenantId) != false))
        {
            var scope = PlatformTenantScope.Create(scopes, tenant.TenantId); // a tenant ID from the registry, never a payload
            await using (scope.ConfigureAwait(false))
            {
                var services = scope.ServiceProvider;
                marked += await SuspensionTakedown.MarkTenantAsync(
                    services.GetRequiredService<PublishingStore>(), services.GetRequiredService<ITenancyApi>(), tenant.TenantId, MarkReason, clock,
                    cancellationToken,
                    only: manifest => manifest is null || (!manifest.Dirty && (manifest.BuiltStatusVersion is null || manifest.BuiltStatusVersion < tenant.StatusVersion)))
                    .ConfigureAwait(false);
            }
        }

        LogSwept(logger, tenants.Count, marked);
        return marked;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Takedown reconciler: {Tenants} tenant(s) checked, {Marked} manifest(s) marked dirty")]
    private static partial void LogSwept(ILogger logger, int tenants, int marked);
}

/// <summary>
/// Placeholder until the generation-fenced manifest builder (slice 5d, D5-9, D5-17): acknowledges
/// <c>ManifestDirty</c> without writing anything public. The <c>MANIFEST</c> item stays dirty and listed in the
/// WorkIndex (<c>WORK#MANIFEST</c>), so the builder finds it. Never a manifest writer (D5-17).
/// </summary>
internal sealed partial class ManifestDirtyPendingBuilderHandler(ILogger<ManifestDirtyPendingBuilderHandler> logger) : IMessageHandler
{
    public Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var location = message.Read<ManifestDirtyMessage>().LocationId;
        LogPending(logger, location);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Manifest of location {LocationId} is dirty; the builder comes with slice 5d")]
    private static partial void LogPending(ILogger logger, Guid locationId);
}

/// <summary>
/// Tenant purge for Publishing (doc 07 §7.3; TI-11): first every object version under <c>data/t/{tenantId}/</c>
/// in the public data bucket (snapshots), then the table items through TenantIndex. One batch per call.
/// </summary>
internal sealed class PublishingTenantPurge(IAmazonS3 s3, IOptions<S3Options> s3Options, IServiceScopeFactory scopes) : ITenantDataPurge
{
    public string ModuleKey => PublishingModule.PurgeModuleKey;

    public async Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var objects = await S3PrefixPurge.PurgeOnceAsync(
            s3, s3Options.Value.BucketName(PublishingTable.PublicDataBucket), SnapshotStorage.TenantPrefix(tenantId), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return objects > 0
            ? objects
            : await DynamoTenantPurge.PurgeTableOnceAsync(scopes, PublishingTable.Name, tenantId, cancellationToken).ConfigureAwait(false);
    }
}
