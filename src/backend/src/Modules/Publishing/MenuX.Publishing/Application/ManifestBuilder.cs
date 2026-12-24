using System.Security.Cryptography;
using MenuX.Infrastructure.Messaging;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

/// <summary>Points in a manifest build where tests pause, inspect or simulate a crash.</summary>
public enum ManifestBuildStep
{
    AfterClaim,

    /// <summary>The authoritative state was read and the file rendered; the lease check comes next.</summary>
    AfterRead,

    /// <summary>After the lease check, directly before the S3 write.</summary>
    BeforePut,

    /// <summary>The write took effect; the clear comes next.</summary>
    AfterPut,
}

/// <summary>Test hook (no-op in production): called at each <see cref="ManifestBuildStep"/>.</summary>
public interface IManifestBuildObserver
{
    Task OnStepAsync(ManifestBuildStep buildStep, Guid locationId, CancellationToken cancellationToken);
}

internal sealed class NoManifestBuildObserver : IManifestBuildObserver
{
    public Task OnStepAsync(ManifestBuildStep buildStep, Guid locationId, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The manifest builder (doc 04 §4.1; D5-9, D5-13, D5-19): rebuilds one location's public manifest from the
/// authoritative state under a lease. Runs for any tenant status: a tenant that isn't active gets an "unavailable"
/// manifest; one that is being or was deleted gets nothing written (see <see cref="DiscardAsync"/>).
/// <list type="bullet">
/// <item><b>The fence is the conditional S3 write</b> plus the generation check in the clear; the lease only saves
/// work. An older build can't replace a newer file, even if its lease expired and it resumes late.</item>
/// <item>Every claim uses a new random owner value, so no later claim can be mistaken for an earlier one.</item>
/// <item>LOST: a builder that lost its lease never clears; it adds a generation, so a rebuild follows.</item>
/// <item>A known transient fault gives the lease back and lets SQS retry; a crash keeps it until it expires.</item>
/// </list>
/// </summary>
internal sealed partial class ManifestDirtyHandler(
    PublishingStore store, ManifestStorage storage, SnapshotStorage snapshots, PhotoCopies photos, ITenancyApi tenancy, TimeProvider clock,
    IManifestBuildObserver observer,
    ILogger<ManifestDirtyHandler> logger) : IMessageHandler
{
    /// <summary>[A] Build lease (doc 04 §4.1 step 1).</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);

    /// <summary>No write is started with less than this left (step 5).</summary>
    public static readonly TimeSpan MinimumLeaseLeft = TimeSpan.FromSeconds(10);

    /// <summary>Generations built, writes tried per generation and clears tried per write, before giving the lease back.</summary>
    public const int MaxAttempts = 3;

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var locationId = message.Read<ManifestDirtyMessage>().LocationId;
        if (await IsTenantGoneAsync(cancellationToken).ConfigureAwait(false))
        {
            await DiscardAsync(locationId, cancellationToken).ConfigureAwait(false);
            return;
        }

        var now = clock.GetUtcNow();
        var lease = new Lease(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), now + LeaseDuration);
        if (!await store.TryClaimManifestAsync(locationId, lease.Owner, now, lease.Until, cancellationToken).ConfigureAwait(false))
        {
            var state = await store.GetManifestAsync(locationId, cancellationToken).ConfigureAwait(false);
            if (state is not { Dirty: true })
            {
                LogNothingToDo(logger, locationId);
                return; // built through another message, or purged
            }

            // No takeover while a valid lease exists: this message comes back when it ends, never dropped.
            var left = (state.BuildLeaseUntil ?? now) - now;
            throw new MessageDeferredException($"The manifest of location {locationId} is being built.", left > TimeSpan.Zero ? left : TimeSpan.FromSeconds(1));
        }

        try
        {
            await BuildAsync(locationId, lease, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (PublishFaults.IsTransient(e))
        {
            await store.TryReleaseManifestAsync(locationId, lease.Owner, enqueue: false, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    // ---------------------------------------------------------------- the build (doc 04 §4.1 steps 2–7)

    private async Task BuildAsync(Guid locationId, Lease lease, CancellationToken ct)
    {
        await observer.OnStepAsync(ManifestBuildStep.AfterClaim, locationId, ct).ConfigureAwait(false);
        for (var generation = 1; generation <= MaxAttempts; generation++)
        {
            if (!await RenewIfDueAsync(locationId, lease, ct).ConfigureAwait(false))
            {
                await LostAsync(locationId, ct).ConfigureAwait(false);
                return;
            }

            // The generation and its waiting jobs, read before anything this build depends on.
            var state = await store.GetManifestAsync(locationId, ct).ConfigureAwait(false);
            if (!await StillMineAsync(state, locationId, lease, ct).ConfigureAwait(false))
            {
                return;
            }

            if (await WriteAsync(state!, lease, ct).ConfigureAwait(false) is not { } built)
            {
                return;
            }

            await observer.OnStepAsync(ManifestBuildStep.AfterPut, locationId, ct).ConfigureAwait(false);
            if (await ClearAsync(state!, lease, built, ct).ConfigureAwait(false) != ClearResult.NewerGeneration)
            {
                return;
            }

            // Marked again meanwhile: the owner rebuilds the newer generation itself.
        }

        await store.TryReleaseManifestAsync(locationId, lease.Owner, enqueue: true, ct).ConfigureAwait(false);
        LogGaveWay(logger, locationId);
    }

    /// <summary>Steps 2–6; null if the build ended here (lost, discarded or given back).</summary>
    private async Task<ManifestBuilt?> WriteAsync(ManifestState state, Lease lease, CancellationToken ct)
    {
        var locationId = state.LocationId;
        var tenantId = store.TenantId;
        ManifestPut put = new(ManifestPutOutcome.Changed);
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (!await RenewIfDueAsync(locationId, lease, ct).ConfigureAwait(false))
            {
                await LostAsync(locationId, ct).ConfigureAwait(false);
                return null;
            }

            // The ETag first, the authoritative state after it: whatever replaces the file later fails this write.
            var etag = await storage.GetETagAsync(tenantId, locationId, ct).ConfigureAwait(false);
            var location = await tenancy.GetPublicLocationStateAsync(tenantId, locationId, ct).ConfigureAwait(false);
            if (location is null || location.Tenant.IsDeletingOrDeleted)
            {
                await DiscardAsync(locationId, ct).ConfigureAwait(false);
                return null;
            }

            var menus = location.IsAvailable ? await store.ListLiveMenusAsync(locationId, ct).ConfigureAwait(false) : [];
            menus = await PrepareMenusAsync(locationId, menus, lease, ct).ConfigureAwait(false);
            var content = ManifestDocument.Render(state.DirtyVersion, location, menus);
            await observer.OnStepAsync(ManifestBuildStep.AfterRead, locationId, ct).ConfigureAwait(false);

            if (!await StillMineAsync(await store.GetManifestAsync(locationId, ct).ConfigureAwait(false), locationId, lease, ct).ConfigureAwait(false))
            {
                return null;
            }

            await observer.OnStepAsync(ManifestBuildStep.BeforePut, locationId, ct).ConfigureAwait(false);
            if (etag is null && clock.GetUtcNow() >= lease.Until)
            {
                // "Create if absent" can't tell a location that never had a manifest from a purged one, so a late
                // builder must not create it. (An existing file needs no such check: If-Match fails after a purge.)
                await LostAsync(locationId, ct).ConfigureAwait(false);
                return null;
            }

            put = await storage.PutAsync(tenantId, locationId, state.DirtyVersion, content, etag, ct).ConfigureAwait(false);
            if (put.Outcome == ManifestPutOutcome.Written)
            {
                return new ManifestBuilt(state.DirtyVersion, put.ETag!, location.Tenant.StatusVersion, clock.GetUtcNow(), ManifestDocument.Inputs(location));
            }

            LogNotWritten(logger, locationId, put.Outcome, attempt);
            if (!await StillMineAsync(await store.GetManifestAsync(locationId, ct).ConfigureAwait(false), locationId, lease, ct).ConfigureAwait(false))
            {
                return null;
            }
        }

        if (put.Outcome == ManifestPutOutcome.Unknown)
        {
            // S3 is failing: the message's own back-off and DLQ, not a new message each time (D5-19).
            throw new PublishRetryException($"The manifest of location {locationId} could not be written.", put.Error!);
        }

        await store.TryReleaseManifestAsync(locationId, lease.Owner, enqueue: true, ct).ConfigureAwait(false);
        LogGaveWay(logger, locationId);
        return null;
    }

    /// <summary>
    /// Before the manifest points to a live menu: the public copies of its photos (D7-10), and its name from the
    /// snapshot if the commit didn't store it (before slice 7a, D7-14). A missing snapshot never hides the menu
    /// (D6-16): it is listed without either. If the lease is lost here, the check that follows ends the build.
    /// </summary>
    private async Task<IReadOnlyList<PublicationPointer>> PrepareMenusAsync(
        Guid locationId, IReadOnlyList<PublicationPointer> menus, Lease lease, CancellationToken ct)
    {
        var prepared = new List<PublicationPointer>();
        var used = new List<SnapshotPhoto>();
        foreach (var menu in menus)
        {
            var content = await snapshots.GetAsync(menu.SnapshotKey, ct).ConfigureAwait(false);
            if (content is not null)
            {
                used.AddRange(StoredSnapshot.Photos(content));
            }

            prepared.Add(menu.Name is null && content is not null ? menu with { Name = StoredSnapshot.Name(content) } : menu);
        }

        await photos.EnsureAsync(used, () => RenewIfDueAsync(locationId, lease, ct), ct).ConfigureAwait(false);
        return prepared;
    }

    private enum ClearResult
    {
        Ended,
        NewerGeneration,
    }

    private async Task<ClearResult> ClearAsync(ManifestState state, Lease lease, ManifestBuilt built, CancellationToken ct)
    {
        var locationId = state.LocationId;
        for (var attempt = 1; ; attempt++)
        {
            Exception? fault = null;
            try
            {
                if (await store.TryClearManifestAsync(state, lease.Owner, built, ct).ConfigureAwait(false))
                {
                    LogBuilt(logger, locationId, built.Version);
                    return ClearResult.Ended;
                }
            }
            catch (Exception e) when (PublishFaults.IsTransient(e))
            {
                fault = e; // a concurrent marking, or an unknown outcome: the state decides
            }

            var latest = await store.GetManifestAsync(locationId, ct).ConfigureAwait(false);
            if (latest is { } done && done.BuiltVersion == built.Version && done.BuiltETag == built.ETag)
            {
                return ClearResult.Ended; // this clear did take effect
            }

            if (!await StillMineAsync(latest, locationId, lease, ct, TimeSpan.Zero).ConfigureAwait(false))
            {
                return ClearResult.Ended;
            }

            if (latest!.DirtyVersion > built.Version)
            {
                return ClearResult.NewerGeneration;
            }

            if (attempt == MaxAttempts)
            {
                throw new PublishRetryException($"The manifest of location {locationId} was written but not cleared.", fault ?? new TimeoutException());
            }
        }
    }

    // ---------------------------------------------------------------- lease, LOST and deletion

    private sealed class Lease(string owner, DateTimeOffset until)
    {
        public string Owner { get; } = owner;

        public DateTimeOffset Until { get; set; } = until;
    }

    /// <summary>Extends the lease once half of it has passed; false if this claim no longer holds it.</summary>
    private async Task<bool> RenewIfDueAsync(Guid locationId, Lease lease, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (lease.Until - now > LeaseDuration / 2)
        {
            return true;
        }

        var until = now + LeaseDuration;
        if (!await store.TryRenewManifestLeaseAsync(locationId, lease.Owner, now, until, ct).ConfigureAwait(false))
        {
            return false;
        }

        lease.Until = until;
        return true;
    }

    /// <summary>
    /// The state still names this claim, with enough of the lease left. Otherwise the build ends here: LOST, or
    /// discarded if the state is gone.
    /// </summary>
    private async Task<bool> StillMineAsync(ManifestState? state, Guid locationId, Lease lease, CancellationToken ct, TimeSpan? minimumLeft = null)
    {
        if (state is not null && state.BuildLeaseOwner == lease.Owner
            && lease.Until - clock.GetUtcNow() >= (minimumLeft ?? MinimumLeaseLeft))
        {
            return true;
        }

        await LostAsync(locationId, ct).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// LOST (D5-9). Never an upsert, so nothing is re-created after a purge; and if the tenant is being or was
    /// deleted, whatever this builder wrote late is removed again.
    /// </summary>
    private async Task LostAsync(Guid locationId, CancellationToken ct)
    {
        var marked = await store.TryMarkLostAsync(locationId, clock.GetUtcNow(), ct).ConfigureAwait(false);
        LogLost(logger, locationId, marked);
        if (await IsTenantGoneAsync(ct).ConfigureAwait(false))
        {
            await DiscardAsync(locationId, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> IsTenantGoneAsync(CancellationToken ct) =>
        await tenancy.GetTenantStatusAsync(store.TenantId, ct).ConfigureAwait(false) is not { IsDeletingOrDeleted: false };

    /// <summary>
    /// A tenant being or already deleted (doc 07 §7.3; D5-19): no manifest is built. The jobs waiting for this
    /// location end (no build will ever make them LIVE), and the location's public files are removed, which also
    /// undoes a write that landed after the purge. Idempotent; creates nothing.
    /// </summary>
    private async Task DiscardAsync(Guid locationId, CancellationToken ct)
    {
        var state = await store.GetManifestAsync(locationId, ct).ConfigureAwait(false);
        foreach (var job in state?.WaitingJobs ?? [])
        {
            await store.TryEndForDeletedTenantAsync(job, clock.GetUtcNow(), ct).ConfigureAwait(false);
        }

        await storage.RemoveAsync(store.TenantId, locationId, ct).ConfigureAwait(false);
        await photos.RemoveAllAsync(ct).ConfigureAwait(false);
        LogDiscarded(logger, locationId, state?.WaitingJobs.Count ?? 0);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Manifest of location {LocationId} built, generation {Generation}")]
    private static partial void LogBuilt(ILogger logger, Guid locationId, long generation);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Manifest of location {LocationId} is not dirty; message acknowledged")]
    private static partial void LogNothingToDo(ILogger logger, Guid locationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Manifest of location {LocationId} not written ({Outcome}), attempt {Attempt}")]
    private static partial void LogNotWritten(ILogger logger, Guid locationId, ManifestPutOutcome outcome, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Manifest builder of location {LocationId} lost its lease; rebuild requested: {Marked}")]
    private static partial void LogLost(ILogger logger, Guid locationId, bool marked);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Manifest of location {LocationId} still changing after several attempts; rebuild requested")]
    private static partial void LogGaveWay(ILogger logger, Guid locationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant is being deleted: no manifest for location {LocationId}, {Jobs} waiting job(s) ended")]
    private static partial void LogDiscarded(ILogger logger, Guid locationId, int jobs);
}
