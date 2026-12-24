using MenuX.Infrastructure.Reconciliation;
using MenuX.Infrastructure.Tenancy;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

/// <summary>
/// Repairs of one <see cref="PublishingReconciler"/> pass, by rule, and the snapshot check (D6-16), which repairs
/// nothing: a missing snapshot is an alarm for a person, so it isn't counted in <see cref="Total"/>.
/// </summary>
public sealed record PublishingRepairs(
    int Takedown, int StuckManifests, int WaitingJobs, int StuckJobs, int LeftoverLocks, int ChangedInputs, SnapshotCheck? Snapshots = null,
    int StuckProjections = 0, int PhotoCopies = 0)
{
    public int Total => Takedown + StuckManifests + WaitingJobs + StuckJobs + LeftoverLocks + ChangedInputs + StuckProjections + PhotoCopies;
}

/// <summary>
/// Publishing's sweep of the scheduled reconciler (doc 04 §4.1 "Reconciler"; D5-18, D6-15), for <b>every</b>
/// business. Each rule finds what waited longer than it should, through the WorkIndex or the tenant registry, and
/// repairs it with the same conditional operation the normal path uses, in a scope of the item's tenant. Nothing is
/// written for a business being or already deleted. It never writes a manifest or the Menus table itself.
/// <list type="number">
/// <item><b>Missed suspension</b>: the takedown reconciler (D5-18), now on the timer.</item>
/// <item><b>Stuck manifests</b>: dirty longer than <see cref="TakedownReconciler.StuckAfter"/> without a valid lease
/// (the message ended in the DLQ) → a new build message.</item>
/// <item><b>Waiting jobs</b>: COMMITTED for longer than <see cref="CommittedAfter"/> → the commit's marking if it never
/// ran, a new marking for an awaited location that isn't dirty and wasn't built, then the LIVE check.</item>
/// <item><b>Stuck jobs</b>: REQUESTED or BUILDING longer than <see cref="JobStuckAfter"/> without a valid lease → a new
/// job message (the handler builds it, or ends it FAILED after its attempts and releases the lock).</item>
/// <item><b>Leftover locks</b>: a menu lock older than <see cref="JobStuckAfter"/> whose job is missing or no longer
/// REQUESTED/BUILDING → released.</item>
/// <item><b>Changed inputs</b>: a built manifest whose stored <c>builtInputs</c> differ from PostgreSQL's current
/// business and location state (a lost location or profile event) → marked.</item>
/// <item><b>Snapshots</b> (slice 6d, D6-16): every live menu's snapshot exists and the bucket keeps old versions, else an
/// alarm. Never repaired here and never hidden from guests: see <see cref="SnapshotGuard"/>.</item>
/// <item><b>Stuck QR and route files</b> (slice 6e): an item waiting for its public file longer than
/// <see cref="JobStuckAfter"/> → a new projection message.</item>
/// <item><b>Photo copies</b> (slice 7a, D7-10): missing public copies of live menus' photos are made again, and copies of
/// deleted photos that no live menu uses are removed: see <see cref="Application.PhotoCopies"/>.</item>
/// </list>
/// </summary>
public sealed partial class PublishingReconciler(
    IServiceScopeFactory scopes, PublishingWorkIndex work, TakedownReconciler takedown, SnapshotGuard snapshots, TimeProvider clock, ILogger<PublishingReconciler> logger)
    : IReconcilerSweep
{
    public const string InputsMarkReason = "location_inputs_changed";
    public const string WaitingMarkReason = "reconciler_waiting_job";

    /// <summary>[A] Doc 04 §4.1: a COMMITTED job older than 5 minutes is re-checked.</summary>
    public static readonly TimeSpan CommittedAfter = TimeSpan.FromMinutes(5);

    /// <summary>[A] As for manifests: longer than the SQS retries, after which the message is in the DLQ.</summary>
    public static readonly TimeSpan JobStuckAfter = TimeSpan.FromMinutes(15);

    public string Name => "publishing";

    public async Task<int> RunOnceAsync(CancellationToken cancellationToken) => (await RunOnceAsync(null, cancellationToken).ConfigureAwait(false)).Total;

    /// <summary>One pass; <paramref name="includeTenant"/> limits it (tests sharing one database), production checks every business.</summary>
    public async Task<PublishingRepairs> RunOnceAsync(Func<Guid, bool>? includeTenant, CancellationToken cancellationToken = default)
    {
        var mine = includeTenant ?? (_ => true);
        var repairs = new PublishingRepairs(
            await takedown.RunOnceAsync(includeTenant, cancellationToken).ConfigureAwait(false),
            await StuckManifestsAsync(mine, cancellationToken).ConfigureAwait(false),
            await WaitingJobsAsync(mine, cancellationToken).ConfigureAwait(false),
            await StuckJobsAsync(mine, cancellationToken).ConfigureAwait(false),
            await LeftoverLocksAsync(mine, cancellationToken).ConfigureAwait(false),
            await ChangedInputsAsync(mine, cancellationToken).ConfigureAwait(false),
            await snapshots.CheckAsync(includeTenant, cancellationToken).ConfigureAwait(false),
            await StuckProjectionsAsync(mine, cancellationToken).ConfigureAwait(false),
            await PhotoCopiesAsync(mine, cancellationToken).ConfigureAwait(false));
        LogPass(logger, repairs.Takedown, repairs.StuckManifests, repairs.WaitingJobs, repairs.StuckJobs, repairs.LeftoverLocks, repairs.ChangedInputs,
            repairs.PhotoCopies);
        return repairs;
    }

    // ---------------------------------------------------------------- the rules

    private async Task<int> StuckManifestsAsync(Func<Guid, bool> mine, CancellationToken ct)
    {
        var stuckBefore = clock.GetUtcNow() - TakedownReconciler.StuckAfter;
        var entries = await work.ListOlderThanAsync("WORK#MANIFEST", stuckBefore, ct).ConfigureAwait(false);
        return await ForEachAsync(entries, mine, async (entry, s, ct) =>
            await s.Store.TryRequeueStuckManifestAsync(entry.PartitionId, clock.GetUtcNow(), stuckBefore, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    private async Task<int> WaitingJobsAsync(Func<Guid, bool> mine, CancellationToken ct)
    {
        var entries = await work.ListOlderThanAsync(
            PublishingStore.JobWorkPartition(JobStatuses.Committed), clock.GetUtcNow() - CommittedAfter, ct).ConfigureAwait(false);
        return await ForEachAsync(entries, mine, async (entry, s, ct) =>
        {
            if (JobId(entry) is not Guid jobId
                || await s.Store.GetJobAsync(entry.PartitionId, jobId, ct).ConfigureAwait(false) is not { Status: JobStatuses.Committed } job)
            {
                return false;
            }

            var repaired = false;
            if (job.AwaitVersions is null)
            {
                repaired = await PublicationCommittedHandler.MarkAsync(s.Store, job, WaitingMarkReason, clock, ct).ConfigureAwait(false) is not null;
            }
            else
            {
                foreach (var (location, version) in job.AwaitVersions)
                {
                    // Dirty ones are the stuck-manifest rule's; a missing or older build that isn't dirty is marked again.
                    if (await s.Store.GetManifestAsync(location, ct).ConfigureAwait(false) is not { } manifest
                        || (!manifest.Dirty && (manifest.BuiltVersion ?? 0) < version))
                    {
                        repaired |= await s.Store.MarkManifestDirtyForJobAsync(location, new WaitingJob(job.MenuId, job.Id), WaitingMarkReason, clock.GetUtcNow(), ct)
                            .ConfigureAwait(false) is not null;
                    }
                }
            }

            // A LIVE check whose message was lost: make it LIVE now if every awaited manifest was built.
            await s.Services.GetRequiredService<PublicationLiveness>().CheckAsync(new WaitingJob(job.MenuId, job.Id), ct).ConfigureAwait(false);
            return repaired || await s.Store.GetJobAsync(job.MenuId, job.Id, ct).ConfigureAwait(false) is { Status: JobStatuses.Live };
        }, ct).ConfigureAwait(false);
    }

    private async Task<int> StuckJobsAsync(Func<Guid, bool> mine, CancellationToken ct)
    {
        var stuckBefore = clock.GetUtcNow() - JobStuckAfter;
        var repaired = 0;
        foreach (var status in new[] { JobStatuses.Requested, JobStatuses.Building })
        {
            var entries = await work.ListOlderThanAsync(PublishingStore.JobWorkPartition(status), stuckBefore, ct).ConfigureAwait(false);
            repaired += await ForEachAsync(entries, mine, async (entry, s, ct) => JobId(entry) is Guid jobId
                && await s.Store.TryRequeueStuckJobAsync(entry.PartitionId, jobId, clock.GetUtcNow(), stuckBefore, ct).ConfigureAwait(false), ct)
                .ConfigureAwait(false);
        }

        return repaired;
    }

    private async Task<int> StuckProjectionsAsync(Func<Guid, bool> mine, CancellationToken ct)
    {
        var entries = await work.ListProjectionsOlderThanAsync(clock.GetUtcNow() - JobStuckAfter, ct).ConfigureAwait(false);
        var keys = entries.ToDictionary(e => e.Key.Pk, e => e.Key, StringComparer.Ordinal);
        // The partition key rides in the entry's sort-key slot; ForEachAsync scopes and skips deleted businesses.
        return await ForEachAsync(
            [.. entries.Select(e => new WorkEntry(e.TenantId, Guid.Empty, e.Key.Pk))], mine,
            async (entry, s, ct) => await s.Store.TryRequestProjectionAsync(keys[entry.SortKey], clock.GetUtcNow(), ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
    }

    private async Task<int> LeftoverLocksAsync(Func<Guid, bool> mine, CancellationToken ct)
    {
        var entries = await work.ListOlderThanAsync(PublishingStore.ActiveJobWorkPartition, clock.GetUtcNow() - JobStuckAfter, ct).ConfigureAwait(false);
        return await ForEachAsync(entries, mine, async (entry, s, ct) =>
        {
            var menuId = entry.PartitionId;
            if (await s.Store.GetActiveJobAsync(menuId, ct).ConfigureAwait(false) is not { } held
                || await s.Store.GetJobAsync(menuId, held.JobId, ct).ConfigureAwait(false) is { Status: JobStatuses.Requested or JobStatuses.Building })
            {
                return false;
            }

            return await s.Store.TryReleaseLeftoverLockAsync(menuId, held.JobId, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task<int> ChangedInputsAsync(Func<Guid, bool> mine, CancellationToken ct)
    {
        IReadOnlyList<TenantStatusSnapshot> tenants;
        var listing = scopes.CreateAsyncScope();
        await using (listing.ConfigureAwait(false))
        {
            tenants = await listing.ServiceProvider.GetRequiredService<ITenancyApi>().ListTenantsForReconcilerAsync(ct).ConfigureAwait(false);
        }

        var marked = 0;
        foreach (var tenant in tenants.Where(t => mine(t.TenantId)))
        {
            var scope = PlatformTenantScope.Create(scopes, tenant.TenantId); // a tenant ID from the registry, never a payload
            await using (scope.ConfigureAwait(false))
            {
                var store = scope.ServiceProvider.GetRequiredService<PublishingStore>();
                var tenancy = scope.ServiceProvider.GetRequiredService<ITenancyApi>();
                foreach (var entry in await tenancy.ListPublicLocationStatesAsync(tenant.TenantId, ct).ConfigureAwait(false))
                {
                    // Never built (nothing public to correct), or dirty (a build follows): nothing to do here.
                    if (await store.GetManifestAsync(entry.LocationId, ct).ConfigureAwait(false) is not { Dirty: false } manifest
                        || manifest.BuiltInputs == ManifestDocument.Inputs(entry.State)
                        || await tenancy.GetTenantStatusAsync(tenant.TenantId, ct).ConfigureAwait(false) is not { IsDeletingOrDeleted: false })
                    {
                        continue;
                    }

                    await store.MarkManifestDirtyAsync(entry.LocationId, InputsMarkReason, clock.GetUtcNow(), ct).ConfigureAwait(false);
                    marked++;
                }
            }
        }

        return marked;
    }

    private async Task<int> PhotoCopiesAsync(Func<Guid, bool> mine, CancellationToken ct)
    {
        IReadOnlyList<TenantStatusSnapshot> tenants;
        var listing = scopes.CreateAsyncScope();
        await using (listing.ConfigureAwait(false))
        {
            tenants = await listing.ServiceProvider.GetRequiredService<ITenancyApi>().ListTenantsForReconcilerAsync(ct).ConfigureAwait(false);
        }

        var repaired = 0;
        foreach (var tenant in tenants.Where(t => mine(t.TenantId)))
        {
            var scope = PlatformTenantScope.Create(scopes, tenant.TenantId); // a tenant ID from the registry
            await using (scope.ConfigureAwait(false))
            {
                repaired += await scope.ServiceProvider.GetRequiredService<PhotoCopies>().SweepAsync(ct).ConfigureAwait(false);
            }
        }

        return repaired;
    }

    // ---------------------------------------------------------------- helpers

    private sealed record TenantScopeServices(IServiceProvider Services, PublishingStore Store);

    /// <summary>
    /// Runs <paramref name="repair"/> for each entry of an included tenant that isn't being or already deleted (the purge
    /// removes its data, and a repair must not re-create items after it), in a scope of that tenant; counts the repairs.
    /// </summary>
    private async Task<int> ForEachAsync(
        IReadOnlyList<WorkEntry> entries, Func<Guid, bool> mine, Func<WorkEntry, TenantScopeServices, CancellationToken, Task<bool>> repair, CancellationToken ct)
    {
        var repaired = 0;
        foreach (var entry in entries.Where(e => mine(e.TenantId)))
        {
            var scope = PlatformTenantScope.Create(scopes, entry.TenantId); // the item's own tenant, from its key
            await using (scope.ConfigureAwait(false))
            {
                var services = scope.ServiceProvider;
                if (await services.GetRequiredService<ITenancyApi>().GetTenantStatusAsync(entry.TenantId, ct).ConfigureAwait(false) is not { IsDeletingOrDeleted: false })
                {
                    continue;
                }

                if (await repair(entry, new TenantScopeServices(services, services.GetRequiredService<PublishingStore>()), ct).ConfigureAwait(false))
                {
                    repaired++;
                }
            }
        }

        return repaired;
    }

    private static Guid? JobId(WorkEntry entry) =>
        entry.SortKey.StartsWith("JOB#", StringComparison.Ordinal) && Guid.TryParse(entry.SortKey.AsSpan(4), out var id) ? id : null;

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Publishing reconciler: {Takedown} takedown, {StuckManifests} stuck manifest(s), {WaitingJobs} waiting job(s), {StuckJobs} stuck job(s), {LeftoverLocks} leftover lock(s), {ChangedInputs} changed input(s), {PhotoCopies} photo copies")]
    private static partial void LogPass(ILogger logger, int takedown, int stuckManifests, int waitingJobs, int stuckJobs, int leftoverLocks, int changedInputs,
        int photoCopies);
}
