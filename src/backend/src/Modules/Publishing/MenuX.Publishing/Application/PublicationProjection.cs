using MenuX.Infrastructure.Messaging;
using MenuX.Publishing.Contracts;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

/// <summary>
/// Projection of a commit (doc 04 §4.1 step 7; D5-9, D5-19): marks every affected location — the new ones and those
/// the menu left — and stores the generation each marking produced as the job's <c>awaitVersions</c>. For any tenant
/// status: a commit that landed after a suspension must still be rebuilt (as "unavailable"). No inbox: until
/// <c>awaitVersions</c> is stored a redelivery marks again, which only adds a rebuild; after that it only re-checks.
/// </summary>
internal sealed partial class PublicationCommittedHandler(
    PublishingStore store, PublicationLiveness liveness, TimeProvider clock, ILogger<PublicationCommittedHandler> logger) : IMessageHandler
{
    public const string MarkReason = "publication_committed";

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var committed = message.Read<MenuPublicationCommittedEvent>();
        var waiting = new WaitingJob(committed.MenuId, committed.JobId);
        var job = await store.GetJobAsync(committed.MenuId, committed.JobId, cancellationToken).ConfigureAwait(false);
        if (job is not { Status: JobStatuses.Committed })
        {
            LogAlreadyDone(logger, committed.JobId); // LIVE (every location was rebuilt), ended, or purged
            return;
        }

        if (await liveness.EndIfTenantGoneAsync(waiting, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (job.AwaitVersions is null)
        {
            if (await MarkAsync(store, job, MarkReason, clock, cancellationToken).ConfigureAwait(false) is not int count)
            {
                return; // the job ended or was purged meanwhile
            }

            LogMarked(logger, job.Id, count);
        }

        // Builds that finished before awaitVersions was stored checked too early, so check once here.
        await liveness.CheckAsync(waiting, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks every affected location for the job and stores the generations as <c>awaitVersions</c> (also used by the
    /// reconciler when this event's message ended in the DLQ). Null if the job ended or was purged meanwhile.
    /// </summary>
    public static async Task<int?> MarkAsync(PublishingStore store, PublishJob job, string reason, TimeProvider clock, CancellationToken ct)
    {
        var waiting = new WaitingJob(job.MenuId, job.Id);
        var versions = new Dictionary<Guid, long>();
        foreach (var location in job.AffectedLocations)
        {
            if (await store.MarkManifestDirtyForJobAsync(location, waiting, reason, clock.GetUtcNow(), ct).ConfigureAwait(false) is not long version)
            {
                return null;
            }

            versions[location] = version;
        }

        await store.TrySetAwaitVersionsAsync(job, versions, clock.GetUtcNow(), ct).ConfigureAwait(false);
        return versions.Count;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Publish job {JobId}: {Count} location(s) marked for a manifest rebuild")]
    private static partial void LogMarked(ILogger logger, Guid jobId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Publish job {JobId} no longer waits for manifests; event acknowledged")]
    private static partial void LogAlreadyDone(ILogger logger, Guid jobId);
}

/// <summary>The LIVE check that a manifest's clear enqueues for every job that waited for it (D5-19).</summary>
internal sealed class LiveCheckHandler(PublicationLiveness liveness) : IMessageHandler
{
    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        foreach (var job in message.Read<LiveCheckMessage>().Jobs)
        {
            await liveness.CheckAsync(job, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// COMMITTED → LIVE once every affected location's <c>builtVersion</c> has reached the awaited one. Whoever comes
/// last decides: each clear triggers a check, and the commit handler checks after storing <c>awaitVersions</c>.
/// </summary>
public sealed partial class PublicationLiveness(
    PublishingStore store, ITenancyApi tenancy, TimeProvider clock, ILogger<PublicationLiveness> logger)
{
    /// <summary>Makes the job LIVE if it can be; idempotent.</summary>
    public async Task CheckAsync(WaitingJob waiting, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        var job = await store.GetJobAsync(waiting.MenuId, waiting.JobId, ct).ConfigureAwait(false);
        if (job is not { Status: JobStatuses.Committed } || await EndIfTenantGoneAsync(waiting, ct).ConfigureAwait(false) || job.AwaitVersions is null)
        {
            return;
        }

        foreach (var (location, version) in job.AwaitVersions)
        {
            if (await store.GetManifestAsync(location, ct).ConfigureAwait(false) is not { BuiltVersion: long built } || built < version)
            {
                return; // that location's clear triggers the next check
            }
        }

        if (await store.TryMakeLiveAsync(job, clock.GetUtcNow(), ct).ConfigureAwait(false))
        {
            LogLive(logger, job.Id, job.MenuId);
        }
    }

    /// <summary>
    /// A tenant being or already deleted gets no manifests, so its committed jobs end here instead of waiting
    /// forever. True if the tenant is gone.
    /// </summary>
    public async Task<bool> EndIfTenantGoneAsync(WaitingJob waiting, CancellationToken ct)
    {
        if (await tenancy.GetTenantStatusAsync(store.TenantId, ct).ConfigureAwait(false) is { IsDeletingOrDeleted: false })
        {
            return false;
        }

        if (await store.TryEndForDeletedTenantAsync(waiting, clock.GetUtcNow(), ct).ConfigureAwait(false))
        {
            LogEnded(logger, waiting.JobId);
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Publish job {JobId} is LIVE for menu {MenuId}")]
    private static partial void LogLive(ILogger logger, Guid jobId, Guid menuId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Publish job {JobId} ended: the tenant is being deleted")]
    private static partial void LogEnded(ILogger logger, Guid jobId);
}
