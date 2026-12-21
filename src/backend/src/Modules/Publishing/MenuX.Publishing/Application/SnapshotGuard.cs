using MenuX.Infrastructure.Telemetry;
using MenuX.Infrastructure.Tenancy;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

/// <summary>A live menu's published snapshot: what the guest page loads.</summary>
public sealed record LiveSnapshot(Guid TenantId, Guid MenuId, long PublishNumber, string SnapshotKey, string Checksum);

/// <summary>One snapshot check: whether the bucket keeps old versions, and the live snapshots that are missing.</summary>
public sealed record SnapshotCheck(bool VersioningEnabled, IReadOnlyList<LiveSnapshot> Missing);

/// <summary>What a restore did for one missing snapshot.</summary>
public sealed record SnapshotRestoreResult(LiveSnapshot Snapshot, SnapshotRestore Outcome);

/// <summary>
/// Published snapshots are <b>stored content, not rebuildable files</b> (slice 6d, D6-16): each version's content
/// exists only in S3, and the database can't recreate it (the draft has moved on). This guard
/// <list type="bullet">
/// <item>checks, on the reconciler's timer, that the bucket keeps old versions and that every live menu's snapshot
/// exists, and raises an alarm (error log + <c>menux.publishing.snapshots_missing</c>) for each missing one. It never
/// changes what guests see: the manifest keeps listing the menu;</item>
/// <item>restores missing snapshots on request (worker command <c>restore-snapshots</c>) from an earlier S3 version
/// whose bytes match the recorded checksum. If none matches, the only repair is republishing the menu.</item>
/// </list>
/// Businesses being or already deleted are skipped (their purge removes the files on purpose).
/// </summary>
public sealed partial class SnapshotGuard(IServiceScopeFactory scopes, ILogger<SnapshotGuard> logger)
{
    /// <summary>Checks every included business; logs and counts what it finds.</summary>
    public async Task<SnapshotCheck> CheckAsync(Func<Guid, bool>? includeTenant, CancellationToken ct)
    {
        var versioning = true;
        var missing = new List<LiveSnapshot>();
        var first = true;
        await ForEachLiveAsync(includeTenant, async (snapshot, storage) =>
        {
            if (first)
            {
                first = false;
                versioning = await storage.IsVersioningEnabledAsync(ct).ConfigureAwait(false);
            }

            if (!await storage.ExistsAsync(snapshot.SnapshotKey, ct).ConfigureAwait(false))
            {
                missing.Add(snapshot);
                LogMissing(logger, snapshot.TenantId, snapshot.MenuId, snapshot.PublishNumber);
            }
        }, ct).ConfigureAwait(false);

        if (!versioning)
        {
            LogVersioningOff(logger);
            MenuXTelemetry.SnapshotVersioningOff.Add(1);
        }

        if (missing.Count > 0)
        {
            MenuXTelemetry.SnapshotsMissing.Add(missing.Count);
        }

        return new SnapshotCheck(versioning, missing);
    }

    /// <summary>Restores the missing live snapshots of one business, or of all; repeatable.</summary>
    public async Task<IReadOnlyList<SnapshotRestoreResult>> RestoreAsync(Guid? tenantId, CancellationToken ct)
    {
        var results = new List<SnapshotRestoreResult>();
        await ForEachLiveAsync(id => tenantId is null || id == tenantId, async (snapshot, storage) =>
        {
            var outcome = await storage.RestoreAsync(snapshot.SnapshotKey, snapshot.Checksum, ct).ConfigureAwait(false);
            if (outcome != SnapshotRestore.Present)
            {
                results.Add(new SnapshotRestoreResult(snapshot, outcome));
                LogRestore(logger, snapshot.TenantId, snapshot.MenuId, snapshot.PublishNumber, outcome);
            }
        }, ct).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Each live menu of each included business once: the <c>CURRENT</c> pointers listed at its locations
    /// (LIVE only; a menu at several locations counts once), in a scope of that business.
    /// </summary>
    private async Task ForEachLiveAsync(Func<Guid, bool>? includeTenant, Func<LiveSnapshot, SnapshotStorage, Task> action, CancellationToken ct)
    {
        IReadOnlyList<TenantStatusSnapshot> tenants;
        var listing = scopes.CreateAsyncScope();
        await using (listing.ConfigureAwait(false))
        {
            tenants = await listing.ServiceProvider.GetRequiredService<ITenancyApi>().ListTenantsForReconcilerAsync(ct).ConfigureAwait(false);
        }

        foreach (var tenant in tenants.Where(t => includeTenant?.Invoke(t.TenantId) ?? true))
        {
            var scope = PlatformTenantScope.Create(scopes, tenant.TenantId); // a tenant ID from the registry
            await using (scope.ConfigureAwait(false))
            {
                var store = scope.ServiceProvider.GetRequiredService<PublishingStore>();
                var storage = scope.ServiceProvider.GetRequiredService<SnapshotStorage>();
                var tenancy = scope.ServiceProvider.GetRequiredService<ITenancyApi>();
                var seen = new HashSet<Guid>();
                foreach (var location in await tenancy.ListPublicLocationStatesAsync(tenant.TenantId, ct).ConfigureAwait(false))
                {
                    foreach (var pointer in await store.ListLiveMenusAsync(location.LocationId, ct).ConfigureAwait(false))
                    {
                        if (pointer.Status == PointerStatuses.Live && seen.Add(pointer.MenuId))
                        {
                            await action(new LiveSnapshot(tenant.TenantId, pointer.MenuId, pointer.PublishNumber, pointer.SnapshotKey, pointer.Checksum), storage)
                                .ConfigureAwait(false);
                        }
                    }
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Snapshot of live menu {MenuId} (tenant {TenantId}, version {PublishNumber}) is missing: restore it from S3 versioning or republish")]
    private static partial void LogMissing(ILogger logger, Guid tenantId, Guid menuId, long publishNumber);

    [LoggerMessage(Level = LogLevel.Error, Message = "The snapshot bucket does not keep old versions: a deleted snapshot could not be restored")]
    private static partial void LogVersioningOff(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Snapshot of menu {MenuId} (tenant {TenantId}, version {PublishNumber}): {Outcome}")]
    private static partial void LogRestore(ILogger logger, Guid tenantId, Guid menuId, long publishNumber, SnapshotRestore outcome);
}
