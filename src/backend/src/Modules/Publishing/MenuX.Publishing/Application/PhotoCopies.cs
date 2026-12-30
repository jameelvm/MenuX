using MenuX.Media.Contracts;
using MenuX.Menus.Contracts;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

/// <summary>
/// The public copies of published photos (D7-10; doc 04 §4.1 "Public photo copies"), for the current tenant. Guests never
/// read the media bucket. Copies are made only for menus that are <b>live</b> (a committed <c>CURRENT</c>): by the manifest
/// builder, before the manifest points to the menu, so a failed or superseded publish exposes nothing.
/// </summary>
public sealed partial class PhotoCopies(
    PublishingStore store, PublishingWorkIndex work, PhotoStorage storage, SnapshotStorage snapshots, IMediaApi media, ITenancyApi tenancy,
    IMenuPublishSourceApi menus, TimeProvider clock, ILogger<PhotoCopies> logger)
{
    /// <summary>[A] Photos copied at the same time.</summary>
    private const int Parallel = 8;

    /// <summary>
    /// Copies what is missing of <paramref name="photos"/>; returns the number of files copied. A photo whose source is
    /// gone (deleted after it was published) is logged and left out: it must not keep the menu from guests.
    /// <paramref name="keepGoing"/> runs between groups (the builder renews its lease); false stops early, and the copies
    /// made so far stay for the next attempt.
    /// </summary>
    public async Task<int> EnsureAsync(IEnumerable<SnapshotPhoto> photos, Func<Task<bool>>? keepGoing, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(photos);
        var tenantId = store.TenantId;
        var wanted = photos.SelectMany(p => p.RenditionKeys.Select(k => (p.AssetId, Source: k, Target: PhotoStorage.Key(tenantId, p.AssetId, k))))
            .DistinctBy(f => f.Target).ToList();
        if (wanted.Count == 0)
        {
            return 0;
        }

        var existing = await storage.ListAsync(tenantId, ct).ConfigureAwait(false);
        var copied = 0;
        foreach (var group in wanted.Where(f => !existing.Contains(f.Target)).Chunk(Parallel))
        {
            if (keepGoing is not null && !await keepGoing().ConfigureAwait(false))
            {
                break;
            }

            copied += (await Task.WhenAll(group.Select(f => CopyAsync(f.AssetId, f.Source, f.Target, ct))).ConfigureAwait(false)).Count(done => done);
        }

        // The purge starts after the status changed: if the tenant isn't being deleted now, the purge will see these
        // copies; if it is, they may have landed after it, so they are removed here.
        if (copied > 0 && await tenancy.GetTenantStatusAsync(tenantId, ct).ConfigureAwait(false) is not { IsDeletingOrDeleted: false })
        {
            await RemoveAllAsync(ct).ConfigureAwait(false);
            return 0;
        }

        return copied;
    }

    /// <summary>For a tenant being or already deleted: undoes copies that landed after the purge.</summary>
    public Task RemoveAllAsync(CancellationToken ct) => storage.RemoveAsync(store.TenantId, assetId: null, ct);

    /// <summary>
    /// The reconciler's repair: copies missing for live menus, and removal of copies that nothing needs. Returns the
    /// number of files copied plus photos removed.
    /// <para>A copy is needed while a live menu <b>or a retained version that can still be restored</b> references it. Copies
    /// are only made for committed versions, and the cleanup of old versions removes theirs itself
    /// (<see cref="RemoveUnusedAsync"/>), so what is left here is a photo deleted in Media (D6-4).</para>
    /// <para>Safe against a publish or restore at the same time by the order of the reads: (1) the photo is deleted in
    /// Media, so any job that checks its photos from now on is refused; (2) no job is active, so none checked before;
    /// (3) no live menu uses it. No later commit can then bring it back.</para>
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var tenantId = store.TenantId;
        var (live, _) = await LivePhotosAsync(ct).ConfigureAwait(false);
        var repaired = await EnsureAsync(live, keepGoing: null, ct).ConfigureAwait(false);

        var used = live.Select(p => p.AssetId).ToHashSet();
        var unused = (await storage.ListAsync(tenantId, ct).ConfigureAwait(false))
            .Select(k => PhotoStorage.AssetId(tenantId, k)).OfType<Guid>().Where(id => !used.Contains(id)).Distinct().ToList();
        if (unused.Count == 0)
        {
            return repaired;
        }

        var ready = (await media.GetReadyImagesAsync(unused, ct).ConfigureAwait(false)).Select(i => i.AssetId).ToHashSet();
        var deleted = unused.Where(id => !ready.Contains(id)).ToList();
        if (deleted.Count == 0 || await work.HasActiveJobAsync(tenantId, clock.GetUtcNow(), ct).ConfigureAwait(false))
        {
            return repaired; // still restorable, or decided at the next pass
        }

        var (now, complete) = await LivePhotosAsync(ct).ConfigureAwait(false);
        if (!complete)
        {
            return repaired; // a live snapshot can't be read (alarm: SnapshotGuard): what it uses is unknown
        }

        foreach (var assetId in deleted.Except(now.Select(p => p.AssetId)))
        {
            await storage.RemoveAsync(tenantId, assetId, ct).ConfigureAwait(false);
            LogRemoved(logger, assetId);
            repaired++;
        }

        return repaired;
    }

    /// <summary>
    /// For the cleanup of old versions (D7-10, D8-10): removes the copies of <paramref name="candidates"/> that neither a live
    /// menu nor a version that can be restored uses. False, and nothing removed, if a live snapshot can't be read. The private
    /// originals are never touched.
    /// <para>A publish at the same time can bring such a photo back. Its manifest builder copies what is missing after the
    /// commit, so only a commit before the last read here could have counted on the copy; that read makes it again.</para>
    /// </summary>
    public async Task<bool> RemoveUnusedAsync(IReadOnlySet<Guid> candidates, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0)
        {
            return true;
        }

        var unused = candidates.ToHashSet();
        foreach (var menuId in await menus.ListMenuIdsAsync(ct).ConfigureAwait(false))
        {
            var versions = await store.ListAllVersionsAsync(menuId, ct).ConfigureAwait(false);
            var current = await store.GetCurrentAsync(menuId, ct).ConfigureAwait(false);
            foreach (var key in VersionRetention.KeptKeys(versions, current))
            {
                if (await snapshots.GetAsync(key, ct).ConfigureAwait(false) is { } content)
                {
                    unused.ExceptWith(StoredSnapshot.Photos(content).Select(p => p.AssetId));
                }
                else if (current?.Status == PointerStatuses.Live && current.SnapshotKey == key)
                {
                    return false; // alarm: SnapshotGuard; what guests see here is unknown
                }
            }
        }

        foreach (var assetId in unused)
        {
            await storage.RemoveAsync(store.TenantId, assetId, ct).ConfigureAwait(false);
            LogRemoved(logger, assetId);
        }

        var (live, _) = await LivePhotosAsync(ct).ConfigureAwait(false);
        await EnsureAsync(live.Where(p => unused.Contains(p.AssetId)), keepGoing: null, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The photos of every live menu, whatever the tenant's status; not complete if a snapshot is missing.</summary>
    private async Task<(IReadOnlyList<SnapshotPhoto> Photos, bool Complete)> LivePhotosAsync(CancellationToken ct)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var location in await tenancy.ListTenantLocationIdsAsync(store.TenantId, ct).ConfigureAwait(false))
        {
            keys.UnionWith((await store.ListLiveMenusAsync(location, ct).ConfigureAwait(false)).Select(m => m.SnapshotKey));
        }

        var photos = new List<SnapshotPhoto>();
        var complete = true;
        foreach (var key in keys)
        {
            if (await snapshots.GetAsync(key, ct).ConfigureAwait(false) is { } content)
            {
                photos.AddRange(StoredSnapshot.Photos(content));
            }
            else
            {
                complete = false;
            }
        }

        return (photos, complete);
    }

    private async Task<bool> CopyAsync(Guid assetId, string source, string target, CancellationToken ct)
    {
        if (await media.ReadRenditionAsync(assetId, source, ct).ConfigureAwait(false) is not { } content)
        {
            LogSourceMissing(logger, assetId);
            return false;
        }

        await storage.PutAsync(target, content, ct).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Photo {AssetId} of a live menu has no source file and no public copy: guests see no photo until the menu is published again")]
    private static partial void LogSourceMissing(ILogger logger, Guid assetId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Public copy of photo {AssetId} removed: nothing published needs it")]
    private static partial void LogRemoved(ILogger logger, Guid assetId);
}
