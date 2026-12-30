using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Reconciliation;
using MenuX.Infrastructure.Tenancy;
using MenuX.Menus.Contracts;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

/// <summary>
/// Once a day (slice 8e-7; D5-5, D8-10): counts for every possible age what a cleanup would remove (shown to Super Admins
/// before they change it) and, unless it is switched off, sends one message for each menu with something to clean up. It
/// changes no version itself: <see cref="VersionCleanupHandler"/> decides again with fresh reads. Returns 0: routine, not a repair.
/// </summary>
public sealed partial class VersionCleanupSweep(
    IServiceScopeFactory scopes, VersionCleanupPlanStore plans, TimeProvider clock, ILogger<VersionCleanupSweep> logger) : IReconcilerSweep
{
    public static readonly TimeSpan Every = TimeSpan.FromDays(1);

    public string Name => "version_cleanup";

    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        await RunIfDueAsync(null, cancellationToken).ConfigureAwait(false);
        return 0;
    }

    /// <summary>False if the last pass was less than a day ago. <paramref name="includeTenant"/> is for tests sharing one database.</summary>
    public async Task<bool> RunIfDueAsync(Func<Guid, bool>? includeTenant, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var plan = await plans.ReadAsync(ct).ConfigureAwait(false);
        if (plan.LastRunAt > now - Every)
        {
            return false;
        }

        IReadOnlyList<TenantStatusSnapshot> tenants;
        var listing = scopes.CreateAsyncScope();
        await using (listing.ConfigureAwait(false))
        {
            tenants = await listing.ServiceProvider.GetRequiredService<ITenancyApi>().ListTenantsForReconcilerAsync(ct).ConfigureAwait(false);
        }

        var versions = new int[VersionRetention.MaxAgeMonths + 1];
        var businesses = new int[VersionRetention.MaxAgeMonths + 1];
        var menus = 0;
        foreach (var tenant in tenants.Where(t => includeTenant?.Invoke(t.TenantId) ?? true))
        {
            try
            {
                menus += await TenantAsync(tenant.TenantId, plan, now, versions, businesses, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // One business must not stop the others; it is tried again tomorrow.
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogTenantFailed(logger, e, tenant.TenantId);
            }
        }

        await plans.CompleteRunAsync(
            [.. Ages.Select(age => new VersionCleanupCount(age, versions[age], businesses[age]))], now, ct).ConfigureAwait(false);
        LogRun(logger, menus, plan.Enabled);
        return true;
    }

    private static IEnumerable<int> Ages =>
        Enumerable.Range(VersionRetention.MinAgeMonths, VersionRetention.MaxAgeMonths - VersionRetention.MinAgeMonths + 1);

    private async Task<int> TenantAsync(Guid tenantId, VersionCleanupPlan plan, DateTimeOffset now, int[] versions, int[] businesses, CancellationToken ct)
    {
        var scope = PlatformTenantScope.Create(scopes, tenantId); // a tenant ID from the registry
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<PublishingStore>();
            var unprotected = new List<PublishedVersion>();
            var requested = 0;
            foreach (var menuId in await scope.ServiceProvider.GetRequiredService<IMenuPublishSourceApi>().ListMenuIdsAsync(ct).ConfigureAwait(false))
            {
                var all = await store.ListAllVersionsAsync(menuId, ct).ConfigureAwait(false);
                var current = await store.GetCurrentAsync(menuId, ct).ConfigureAwait(false);
                unprotected.AddRange(VersionRetention.Unprotected(all, current));
                if (plan.Enabled
                    && (VersionRetention.Expired(all, current, plan.AgeMonths, now).Count > 0 || VersionRetention.Removable(all, current, now).Count > 0))
                {
                    await store.RequestCleanupAsync(menuId, ct).ConfigureAwait(false);
                    requested++;
                }
            }

            foreach (var age in Ages)
            {
                var count = unprotected.Count(v => VersionRetention.IsOlderThan(v, age, now));
                versions[age] += count;
                businesses[age] += count > 0 ? 1 : 0;
            }

            return requested;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Version cleanup: {Menus} menu(s) have old versions to clean up (switched on: {Enabled})")]
    private static partial void LogRun(ILogger logger, int menus, bool enabled);

    [LoggerMessage(Level = LogLevel.Error, Message = "Version cleanup: tenant {TenantId} could not be checked; it is tried again tomorrow")]
    private static partial void LogTenantFailed(ILogger logger, Exception exception, Guid tenantId);
}

/// <summary>
/// Cleans up one menu (D5-5, D8-10), safe to repeat at any point:
/// <list type="number">
/// <item>Expired versions are marked. From then on they can't be restored; their files stay for the grace period.</item>
/// <item>For versions marked long enough ago: first the public photo copies that only they used, then their files, with the
/// menu locked so that no publish or restore runs in that moment.</item>
/// </list>
/// Nothing happens while the cleanup is switched off, and never for a business being deleted (its purge removes everything).
/// </summary>
public sealed partial class VersionCleanupHandler(
    PublishingStore store, VersionCleanupPlanStore plans, SnapshotStorage snapshots, PhotoCopies photos, ITenancyApi tenancy, TimeProvider clock,
    ILogger<VersionCleanupHandler> logger) : IMessageHandler
{
    /// <summary>Far below the lock's life: a slow delete can't outlive the lock.</summary>
    private static readonly TimeSpan DeleteTimeout = TimeSpan.FromSeconds(30);

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var menuId = message.Read<VersionCleanupMessage>().MenuId;
        var plan = await plans.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!plan.Enabled || await tenancy.GetTenantStatusAsync(store.TenantId, cancellationToken).ConfigureAwait(false) is not { IsDeletingOrDeleted: false })
        {
            return;
        }

        await MarkAsync(menuId, plan.AgeMonths, cancellationToken).ConfigureAwait(false);
        await RemoveAsync(menuId, message.MessageId, cancellationToken).ConfigureAwait(false);
    }

    private async Task MarkAsync(Guid menuId, int ageMonths, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (await store.GetCurrentAsync(menuId, ct).ConfigureAwait(false) is not { } current)
        {
            return;
        }

        var expired = VersionRetention.Expired(await store.ListAllVersionsAsync(menuId, ct).ConfigureAwait(false), current, ageMonths, now);
        if (expired.Count > 0 && await store.TryMarkPurgedAsync(menuId, expired.Select(v => v.PublishNumber), current.PointerRevision, now, ct).ConfigureAwait(false))
        {
            LogMarked(logger, menuId, expired.Count);
        }
    }

    private async Task RemoveAsync(Guid menuId, Guid lockId, CancellationToken ct)
    {
        var keys = (await RemovableAsync(menuId, ct).ConfigureAwait(false)).Select(v => v.SnapshotKey).ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0)
        {
            return;
        }

        // The photos first: which ones a version used is only known while its file exists.
        var used = new HashSet<Guid>();
        foreach (var key in keys)
        {
            if (await snapshots.GetAsync(key, ct).ConfigureAwait(false) is { } content)
            {
                used.UnionWith(StoredSnapshot.Photos(content).Select(p => p.AssetId));
            }
        }

        if (!await photos.RemoveUnusedAsync(used, ct).ConfigureAwait(false)
            || !await store.TryLockForCleanupAsync(menuId, lockId, clock.GetUtcNow(), ct).ConfigureAwait(false))
        {
            return; // the next daily pass tries again
        }

        // Looked up again under the lock: a publish since then may have brought the same content back. If anything below
        // fails, the lock stays: a delete may still take effect, and only the repeated message or the reconciler may go on.
        var removable = (await RemovableAsync(menuId, ct).ConfigureAwait(false)).Where(v => keys.Contains(v.SnapshotKey)).ToList();
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(DeleteTimeout);
            foreach (var key in removable.Select(v => v.SnapshotKey).Distinct(StringComparer.Ordinal))
            {
                await snapshots.DeleteAsync(key, limit.Token).ConfigureAwait(false);
            }
        }

        await store.MarkSnapshotsRemovedAsync(menuId, removable.Select(v => v.PublishNumber), clock.GetUtcNow(), ct).ConfigureAwait(false);
        await store.TryReleaseLeftoverLockAsync(menuId, lockId, ct).ConfigureAwait(false);
        LogRemoved(logger, menuId, removable.Count);
    }

    private async Task<IReadOnlyList<PublishedVersion>> RemovableAsync(Guid menuId, CancellationToken ct)
    {
        var versions = await store.ListAllVersionsAsync(menuId, ct).ConfigureAwait(false);
        return VersionRetention.Removable(versions, await store.GetCurrentAsync(menuId, ct).ConfigureAwait(false), clock.GetUtcNow());
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Version cleanup of menu {MenuId}: {Count} old version(s) can't be restored any more")]
    private static partial void LogMarked(ILogger logger, Guid menuId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Version cleanup of menu {MenuId}: files of {Count} old version(s) removed")]
    private static partial void LogRemoved(ILogger logger, Guid menuId, int count);
}
