using System.Data.Common;
using System.Security.Cryptography;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using MenuX.Catalog.Contracts;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.Media.Contracts;
using MenuX.Menus.Contracts;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Application;

/// <summary>Worker settings for publish jobs (section <c>Publishing:Worker</c>).</summary>
public sealed class PublishWorkerOptions
{
    public const string Section = "Publishing:Worker";

    /// <summary>Lease per claim (doc 04 §4.1: 5 min, equal to the queue's visibility timeout).</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Claims before the job is FAILED (doc 04 §4.1; equal to the queue's maxReceiveCount).</summary>
    public int MaxAttempts { get; set; } = 5;
}

/// <summary>Points in a publish job where tests pause, inspect or simulate a crash.</summary>
public enum PublishJobStep
{
    AfterClaim,
    AfterSourceRead,
    BeforeSnapshotPut,
    BeforeCommit,
    AfterCommit,
}

/// <summary>Test hook (no-op in production): called at each <see cref="PublishJobStep"/>.</summary>
public interface IPublishJobObserver
{
    Task OnStepAsync(PublishJobStep publishStep, Guid jobId, CancellationToken cancellationToken);
}

internal sealed class NoPublishJobObserver : IPublishJobObserver
{
    public Task OnStepAsync(PublishJobStep publishStep, Guid jobId, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>A transient condition: the job keeps its state and the message is retried.</summary>
public sealed class PublishRetryException : Exception
{
    public PublishRetryException()
    {
    }

    public PublishRetryException(string message)
        : base(message)
    {
    }

    public PublishRetryException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The error code if this is still unresolved after the last attempt (default <c>attempts_exhausted</c>).</summary>
    public string? FinalCode { get; init; }
}

internal static class PublishFaults
{
    /// <summary>AWS, database and network faults that a later attempt may not see.</summary>
    public static bool IsTransient(Exception e) =>
        e is PublishRetryException or AmazonServiceException or AmazonClientException or DbException or TimeoutException
            or HttpRequestException or IOException;
}

/// <summary>
/// The PUBLISH, ROLLBACK and UNPUBLISH jobs (doc 04 §4.1 steps 3–6; ADR-10; D5-2, D5-10, D5-11, D5-13, D5-18, D6).
/// Idempotent through conditional transitions (no inbox): claim with a new <c>leaseToken</c>; every later job write is conditional on it, so a worker
/// whose lease expired and was taken over can't change or commit the job. Runs for any tenant status, so a job of a
/// tenant that isn't active ends FAILED <c>tenant_not_active</c> instead of keeping the menu locked.
/// <list type="bullet">
/// <item>A known transient fault gives the lease back and lets SQS retry; after the last attempt the job is FAILED.</item>
/// <item>Anything else (a crash) keeps the lease: the message returns after the visibility timeout (= lease) and the
/// next claim takes over.</item>
/// <item>A valid lease held by another claim: retried later, never dropped (the job's only message).</item>
/// </list>
/// </summary>
internal sealed partial class PublishJobHandler(
    PublishingStore store,
    IMenuPublishSourceApi menus,
    ICatalogApi catalog,
    IMediaApi media,
    ITenancyApi tenancy,
    TenantFencedCommit fence,
    SnapshotStorage snapshots,
    PublishCommitDynamo commitDynamo,
    DynamoTableRegistry tables,
    IOptions<DynamoOptions> dynamoOptions,
    ITenantContext tenant,
    TimeProvider clock,
    IOptions<PublishWorkerOptions> workerOptions,
    IPublishJobObserver observer,
    ILogger<PublishJobHandler> logger) : IMessageHandler
{
    private static readonly string WorkerName = $"{Environment.MachineName}:{Environment.ProcessId}";

    private PublishWorkerOptions Options => workerOptions.Value;

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var request = message.Read<PublishJobRequestedMessage>();
        var job = await store.GetJobAsync(request.MenuId, request.JobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            LogJobMissing(logger, request.JobId);
            return;
        }

        if (job.Status is JobStatuses.Committed or JobStatuses.Live && await store.IsRecheckPendingAsync(job, cancellationToken).ConfigureAwait(false))
        {
            await RetryRecheckAsync(job, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (JobStatuses.IsDoneForWorker(job.Status))
        {
            LogAlreadyDone(logger, job.Id, job.Status);
            return; // redelivery of a finished job: acknowledged and ignored
        }

        var now = clock.GetUtcNow();
        if (job.Status == JobStatuses.Building && job.LeaseUntil > now)
        {
            throw new PublishRetryException($"Job {job.Id} is held by a valid lease until {job.LeaseUntil:O}.");
        }

        if (job.Attempt >= Options.MaxAttempts)
        {
            if (await store.TryFailExhaustedAsync(job, now, Options.MaxAttempts, cancellationToken).ConfigureAwait(false))
            {
                LogFailed(logger, job.Id, PublishErrorCodes.AttemptsExhausted);
                return;
            }

            throw new PublishRetryException($"Job {job.Id} changed while being failed; re-evaluating.");
        }

        var current = await store.GetCurrentAsync(job.MenuId, cancellationToken).ConfigureAwait(false);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var leaseUntil = now + Options.LeaseDuration;

        // A rollback or unpublish keeps the revision its request was checked against (D6-1).
        var expectedRevision = job.Type == JobTypes.Publish ? current?.PointerRevision ?? 0 : job.ExpectedRevision!.Value;
        if (!await store.TryClaimAsync(job, WorkerName, token, now, leaseUntil, expectedRevision, Options.MaxAttempts, cancellationToken).ConfigureAwait(false))
        {
            var latest = await store.GetJobAsync(job.MenuId, job.Id, cancellationToken).ConfigureAwait(false);
            if (latest is null || JobStatuses.IsDoneForWorker(latest.Status))
            {
                return;
            }

            throw new PublishRetryException($"Job {job.Id} could not be claimed; another claim holds it.");
        }

        var claimed = job with
        {
            Status = JobStatuses.Building, LeaseToken = token, LeaseUntil = leaseUntil, Attempt = job.Attempt + 1, ExpectedRevision = expectedRevision,
        };
        var lease = new Lease(token, leaseUntil);
        try
        {
            await RunAsync(claimed, lease, current, cancellationToken).ConfigureAwait(false);
        }
        catch (LeaseLostException)
        {
            LogLeaseLost(logger, claimed.Id);
        }
        catch (Exception e) when (IsTransient(e))
        {
            if (claimed.Attempt >= Options.MaxAttempts)
            {
                var code = (e as PublishRetryException)?.FinalCode ?? PublishErrorCodes.AttemptsExhausted;
                if (await TryFinishAsync(claimed, lease, JobStatuses.Failed, [new(code, FinalMessage(code))], cancellationToken).ConfigureAwait(false))
                {
                    LogFailed(logger, claimed.Id, code);
                }

                return;
            }

            await store.ReleaseLeaseAsync(claimed, token, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    // ---------------------------------------------------------------- the build and the commit

    private async Task RunAsync(PublishJob job, Lease lease, PublicationPointer? current, CancellationToken ct)
    {
        await observer.OnStepAsync(PublishJobStep.AfterClaim, job.Id, ct).ConfigureAwait(false);

        // Fail early for a tenant that isn't active (the commit fence checks again under the lock).
        var status = await tenancy.GetTenantStatusAsync(store.TenantId, ct).ConfigureAwait(false);
        if (status?.Status != TenantStatuses.Active)
        {
            await FinishAsync(job, lease, JobStatuses.Failed, [new(PublishErrorCodes.TenantNotActive, FinalMessage(PublishErrorCodes.TenantNotActive))], ct)
                .ConfigureAwait(false);
            return;
        }

        await (job.Type switch
        {
            JobTypes.Publish => RunPublishAsync(job, lease, current, status.StatusVersion, ct),
            JobTypes.Rollback => RunRollbackAsync(job, lease, current, ct),
            JobTypes.Unpublish => RunUnpublishAsync(job, lease, current, ct),
            _ => throw new InvalidOperationException($"Unknown job type {job.Type}."),
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// ROLLBACK (D6): commits the stored content, schedule and locations of <c>VER#k</c> as a <b>new</b> version. The
    /// snapshot file already exists (content-addressed), so nothing is uploaded and no old version is written. The
    /// photos are checked last, right before the commit.
    /// </summary>
    private async Task RunRollbackAsync(PublishJob job, Lease lease, PublicationPointer? current, CancellationToken ct)
    {
        if (current is null || current.PointerRevision != job.ExpectedRevision)
        {
            await FailAsync(job, lease, PublishErrorCodes.PublicationChanged, ct).ConfigureAwait(false);
            return;
        }

        var version = await store.GetVersionAsync(job.MenuId, job.TargetPublishNumber!.Value, ct).ConfigureAwait(false);
        var content = version is not { PurgedAt: null } ? null : await snapshots.GetAsync(version.SnapshotKey, ct).ConfigureAwait(false);
        if (content is null || !StoredSnapshot.Matches(content, version!.Checksum))
        {
            await FailAsync(job, lease, PublishErrorCodes.VersionUnavailable, ct).ConfigureAwait(false);
            return;
        }

        if (await TooManyLocationsAsync(job, lease, version.LocationIds, current.LocationIds, ct).ConfigureAwait(false))
        {
            return;
        }

        await observer.OnStepAsync(PublishJobStep.BeforeCommit, job.Id, ct).ConfigureAwait(false);
        await RenewIfDueAsync(job, lease, ct).ConfigureAwait(false);
        var photos = StoredSnapshot.Photos(content);
        var ready = await media.GetReadyImagesAsync([.. photos.Select(p => p.AssetId).Distinct()], ct).ConfigureAwait(false);
        if (StoredSnapshot.MissingPhotos(photos, ready) is { Count: > 0 } missing)
        {
            await FinishAsync(job, lease, JobStatuses.Failed, missing, ct).ConfigureAwait(false);
            return;
        }

        await CommitOnceAsync(job, lease, new PublishCommit(
            current.PointerRevision, current.PublishNumber + 1,
            new CommitContent(version.SnapshotKey, version.Checksum, version.SourceDraftVersion, version.SourceChangeSeq, version.Schedule, version.ItemCount,
                StoredSnapshot.Name(content), StoredSnapshot.HasPriceConflict(content)),
            [.. version.LocationIds.Distinct()], current.LocationIds, clock.GetUtcNow(), RolledBackTo: version.PublishNumber), ct).ConfigureAwait(false);
    }

    /// <summary>UNPUBLISH: <c>CURRENT</c> → UNPUBLISHED with no locations; every location it was live at is rebuilt without it.</summary>
    private async Task RunUnpublishAsync(PublishJob job, Lease lease, PublicationPointer? current, CancellationToken ct)
    {
        if (current is not { Status: PointerStatuses.Live } || current.PointerRevision != job.ExpectedRevision)
        {
            await FailAsync(job, lease, PublishErrorCodes.PublicationChanged, ct).ConfigureAwait(false);
            return;
        }

        await observer.OnStepAsync(PublishJobStep.BeforeCommit, job.Id, ct).ConfigureAwait(false);
        await RenewIfDueAsync(job, lease, ct).ConfigureAwait(false);
        await CommitOnceAsync(job, lease, new PublishCommit(
            current.PointerRevision, current.PublishNumber + 1, Content: null, [], current.LocationIds, clock.GetUtcNow()), ct).ConfigureAwait(false);
    }

    /// <summary>A rollback or unpublish is for one publication only: if <c>CURRENT</c> moved, it fails instead of trying again.</summary>
    private async Task CommitOnceAsync(PublishJob job, Lease lease, PublishCommit commit, CancellationToken ct)
    {
        if (await CommitAsync(job, lease, commit, ct).ConfigureAwait(false) == CommitAttempt.RevisionChanged)
        {
            await FailAsync(job, lease, PublishErrorCodes.PublicationChanged, ct).ConfigureAwait(false);
        }
    }

    private Task FailAsync(PublishJob job, Lease lease, string code, CancellationToken ct) =>
        FinishAsync(job, lease, JobStatuses.Failed, [new(code, FinalMessage(code))], ct);

    /// <summary>[D] F4 limits a menu to 90 locations; a commit also rewrites the locations it leaves (P9). True if the job was ended for it.</summary>
    private async Task<bool> TooManyLocationsAsync(PublishJob job, Lease lease, IReadOnlyList<Guid> next, IReadOnlyList<Guid> previous, CancellationToken ct)
    {
        if (next.Union(previous).Count() + PublishingStore.CommitFixedItems <= DynamoItemWriter.MaxTransactionItems)
        {
            return false;
        }

        await FinishAsync(job, lease, JobStatuses.Failed,
            [new(PublishErrorCodes.TooManyLocations, "Too many locations change at once. Change fewer locations, publish, then change the rest.")], ct)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// PUBLISH. <paramref name="buildStatusVersion"/> is the business's <c>status_version</c> read before the draft and
    /// the catalog (D6-13): the commit and UNCHANGED check it under the fence. If it moved, the business was suspended
    /// (and its catalog events dropped) while this build ran, so the build starts again instead of clearing the flag.
    /// </summary>
    private async Task RunPublishAsync(PublishJob job, Lease lease, PublicationPointer? current, long buildStatusVersion, CancellationToken ct)
    {
        // D5-2/D5-16: one consistent draft state; sourceChangeSeq stored before any catalog read.
        var read = await menus.ReadForPublishAsync(job.MenuId, ct).ConfigureAwait(false);
        if (read.Outcome == MenuPublishSourceOutcome.Unstable)
        {
            throw new PublishRetryException("The draft kept changing during the read.");
        }

        if (read.Outcome == MenuPublishSourceOutcome.NotFound || read.Source!.DraftVersion != job.DraftVersion)
        {
            await FinishAsync(job, lease, JobStatuses.Superseded, [], ct).ConfigureAwait(false);
            return;
        }

        var source = read.Source;
        await Guarded(store.SetSourceChangeSeqAsync(job, lease.Token, source.SourceChangeSeq, clock.GetUtcNow(), ct)).ConfigureAwait(false);
        await observer.OnStepAsync(PublishJobStep.AfterSourceRead, job.Id, ct).ConfigureAwait(false);

        var items = await catalog.GetItemsForPublishAsync([.. source.Placements.Select(p => p.ItemId).Distinct()], ct).ConfigureAwait(false);
        var images = await media.GetReadyImagesAsync([.. items.Where(i => i.ImageAssetId is not null).Select(i => i.ImageAssetId!.Value).Distinct()], ct)
            .ConfigureAwait(false);
        var snapshot = SnapshotBuilder.Build(source, items, images);
        if (!snapshot.IsValid)
        {
            await FinishAsync(job, lease, JobStatuses.Failed, snapshot.Errors, ct).ConfigureAwait(false);
            return;
        }

        var schedule = SnapshotBuilder.ScheduleJson(source.Schedule);
        for (var pass = 1; ; pass++)
        {
            var previous = current?.LocationIds ?? [];
            if (await TooManyLocationsAsync(job, lease, source.LocationIds, previous, ct).ConfigureAwait(false))
            {
                return;
            }

            if (current is { Status: PointerStatuses.Live } && current.Checksum == snapshot.Hash && current.Schedule == schedule
                && current.LocationIds.Order().SequenceEqual(source.LocationIds.Distinct().Order()))
            {
                await CompleteUnchangedAsync(job, lease, current, source.SourceChangeSeq, buildStatusVersion, ct).ConfigureAwait(false);
                return;
            }

            await RenewIfDueAsync(job, lease, ct).ConfigureAwait(false);
            await observer.OnStepAsync(PublishJobStep.BeforeSnapshotPut, job.Id, ct).ConfigureAwait(false);
            var key = await snapshots.PutAsync(store.TenantId, snapshot.Hash!, snapshot.Content!, ct).ConfigureAwait(false);
            await observer.OnStepAsync(PublishJobStep.BeforeCommit, job.Id, ct).ConfigureAwait(false);
            await RenewIfDueAsync(job, lease, ct).ConfigureAwait(false);

            var expected = current?.PointerRevision ?? 0;
            var commit = new PublishCommit(
                expected, (current?.PublishNumber ?? 0) + 1,
                new CommitContent(key, snapshot.Hash!, job.DraftVersion!.Value, source.SourceChangeSeq, schedule, snapshot.ItemCount, source.Name),
                [.. source.LocationIds.Distinct()], previous, clock.GetUtcNow());
            var outcome = await CommitAsync(job with { ExpectedRevision = expected }, lease, commit, ct, buildStatusVersion).ConfigureAwait(false);
            if (outcome != CommitAttempt.RevisionChanged)
            {
                return;
            }

            // CURRENT moved since the claim (doc 04 §4.1): compare and commit once more against the new pointer.
            if (pass == 2)
            {
                await FinishAsync(job, lease, JobStatuses.Failed,
                    [new(PublishErrorCodes.PublicationChanged, FinalMessage(PublishErrorCodes.PublicationChanged))], ct).ConfigureAwait(false);
                return;
            }

            current = await store.GetCurrentAsync(job.MenuId, ct).ConfigureAwait(false);
        }
    }

    private enum CommitAttempt
    {
        Done,
        RevisionChanged,
    }

    /// <summary>
    /// The fenced commit (D5-7, D5-13) and every outcome of it (D5-11, D5-18). With <paramref name="buildStatusVersion"/>
    /// (PUBLISH, D6-13), the commit runs only if the locked status row still has that version.
    /// </summary>
    private async Task<CommitAttempt> CommitAsync(PublishJob job, Lease lease, PublishCommit commit, CancellationToken ct, long? buildStatusVersion = null)
    {
        var writes = store.CommitWrites(job, lease.Token, commit);
        var commitWriter = new DynamoItemWriter(commitDynamo.Client, tables, dynamoOptions, tenant);
        FencedCommitResult<bool> result;
        try
        {
            result = await fence.RunAsync(store.TenantId, async (status, token) =>
            {
                if (buildStatusVersion is long built && status.StatusVersion != built)
                {
                    return false; // suspended and reactivated since the build started: nothing committed
                }

                await commitWriter.TransactAsync(writes, cancellationToken: token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (FencedCommitUncertainException uncertain)
        {
            // The commit threw and the lock was lost: did it take effect?
            if (!await CommittedByMeAsync(job, lease, ct).ConfigureAwait(false))
            {
                throw new PublishRetryException("The commit failed and the tenant status lock was lost.", uncertain);
            }

            await AfterCommitAsync(job, lease, uncertain.RecheckRequested, ct).ConfigureAwait(false);
            return CommitAttempt.Done;
        }
        catch (TransactionCanceledException rejected)
        {
            var reasons = rejected.CancellationReasons ?? [];
            if (Failed(reasons, writes.Count - 3))
            {
                throw new LeaseLostException(); // the job is no longer BUILDING with my token
            }

            if (Failed(reasons, 0) || Failed(reasons, 1))
            {
                return CommitAttempt.RevisionChanged;
            }

            throw new PublishRetryException("The commit transaction was cancelled.", rejected);
        }
        catch (Exception e) when (IsTransient(e))
        {
            // The lock held, but the call failed (timeout, throttling): the transaction may still have applied.
            if (!await CommittedByMeAsync(job, lease, ct).ConfigureAwait(false))
            {
                throw;
            }

            await AfterCommitAsync(job, lease, recheckRequested: true, ct).ConfigureAwait(false);
            return CommitAttempt.Done;
        }

        if (result.Outcome is FencedCommitOutcome.Committed or FencedCommitOutcome.CommittedLockLost && !result.Value)
        {
            throw StatusChangedDuringBuild(job);
        }

        switch (result.Outcome)
        {
            case FencedCommitOutcome.Committed:
                await AfterCommitAsync(job, lease, recheckRequested: true, ct).ConfigureAwait(false);
                return CommitAttempt.Done;
            case FencedCommitOutcome.CommittedLockLost:
                await AfterCommitAsync(job, lease, result.RecheckRequested, ct).ConfigureAwait(false);
                return CommitAttempt.Done;
            case FencedCommitOutcome.TenantNotActive:
                await FinishAsync(job, lease, JobStatuses.Failed, [new(PublishErrorCodes.TenantNotActive, FinalMessage(PublishErrorCodes.TenantNotActive))], ct)
                    .ConfigureAwait(false);
                return CommitAttempt.Done;
            case FencedCommitOutcome.TenantStatusUnverified:
                throw new PublishRetryException($"The tenant status could not be verified ({result.Reason}).")
                {
                    FinalCode = PublishErrorCodes.TenantStatusUnverified,
                };
            default:
                throw new InvalidOperationException($"Unexpected fence outcome {result.Outcome}.");
        }
    }

    /// <summary>
    /// After a commit that took effect. If the lock was lost and the status re-check couldn't be written, the job
    /// is marked and a new message retries the re-check (takedown step 6), whatever the attempt: the publish itself
    /// succeeded, so this message is acknowledged. The reconciler is the last line.
    /// </summary>
    private async Task AfterCommitAsync(PublishJob job, Lease lease, bool recheckRequested, CancellationToken ct)
    {
        LogCommitted(logger, job.Id, job.MenuId);
        if (!recheckRequested)
        {
            await store.RequestRecheckRetryAsync(job, lease.Token, ct).ConfigureAwait(false);
            LogRecheckPending(logger, job.Id);
            return;
        }

        await observer.OnStepAsync(PublishJobStep.AfterCommit, job.Id, ct).ConfigureAwait(false);
    }

    private async Task RetryRecheckAsync(PublishJob job, CancellationToken ct)
    {
        await tenancy.RequestTenantStatusRecheckAsync(store.TenantId, TenantFencedCommit.RecheckReason, ct).ConfigureAwait(false);
        await store.ClearRecheckPendingAsync(job, job.LeaseToken!, ct).ConfigureAwait(false);
        LogRecheckRetried(logger, job.Id);
    }

    /// <summary>D5-11 "uncertain commit outcome": a consistent re-read; COMMITTED (or already LIVE) with my token = success.</summary>
    private async Task<bool> CommittedByMeAsync(PublishJob job, Lease lease, CancellationToken ct) =>
        await store.GetJobAsync(job.MenuId, job.Id, ct).ConfigureAwait(false) is { Status: JobStatuses.Committed or JobStatuses.Live } latest
        && latest.LeaseToken == lease.Token;

    /// <summary>
    /// UNCHANGED clears the "unpublished changes" flag too (D5-10), so it runs under the same fence and status-version
    /// check as the commit (D6-13).
    /// </summary>
    private async Task CompleteUnchangedAsync(PublishJob job, Lease lease, PublicationPointer current, long sourceChangeSeq, long buildStatusVersion, CancellationToken ct)
    {
        FencedCommitResult<bool> result;
        try
        {
            result = await fence.RunAsync(store.TenantId, async (status, token) =>
            {
                if (status.StatusVersion != buildStatusVersion)
                {
                    return false;
                }

                await store.CompleteUnchangedAsync(job, lease.Token, current, sourceChangeSeq, clock.GetUtcNow(), token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (FencedCommitUncertainException uncertain)
        {
            if (await store.GetJobAsync(job.MenuId, job.Id, ct).ConfigureAwait(false) is { Status: JobStatuses.Unchanged } latest && latest.LeaseToken == lease.Token)
            {
                LogUnchanged(logger, job.Id, current.PublishNumber);
                return;
            }

            throw new PublishRetryException("UNCHANGED failed and the tenant status lock was lost.", uncertain);
        }
        catch (TransactionCanceledException rejected)
        {
            var reasons = rejected.CancellationReasons ?? [];
            if (Failed(reasons, 0))
            {
                throw new LeaseLostException();
            }

            throw new PublishRetryException("CURRENT changed while completing UNCHANGED.", rejected);
        }

        switch (result.Outcome)
        {
            case FencedCommitOutcome.Committed or FencedCommitOutcome.CommittedLockLost when result.Value:
                LogUnchanged(logger, job.Id, current.PublishNumber);
                return;
            case FencedCommitOutcome.Committed or FencedCommitOutcome.CommittedLockLost:
                throw StatusChangedDuringBuild(job);
            case FencedCommitOutcome.TenantNotActive:
                await FinishAsync(job, lease, JobStatuses.Failed, [new(PublishErrorCodes.TenantNotActive, FinalMessage(PublishErrorCodes.TenantNotActive))], ct)
                    .ConfigureAwait(false);
                return;
            case FencedCommitOutcome.TenantStatusUnverified:
                throw new PublishRetryException($"The tenant status could not be verified ({result.Reason}).")
                {
                    FinalCode = PublishErrorCodes.TenantStatusUnverified,
                };
            default:
                throw new InvalidOperationException($"Unexpected fence outcome {result.Outcome}.");
        }
    }

    /// <summary>D6-13: nothing was committed; the message's retry builds again from a fresh read.</summary>
    private PublishRetryException StatusChangedDuringBuild(PublishJob job)
    {
        LogStatusChanged(logger, job.Id);
        return new PublishRetryException($"The business's status changed while job {job.Id} was building; building again.");
    }

    // ---------------------------------------------------------------- lease helpers

    private sealed class Lease(string token, DateTimeOffset until)
    {
        public string Token { get; } = token;

        public DateTimeOffset Until { get; set; } = until;
    }

    private sealed class LeaseLostException : Exception
    {
    }

    /// <summary>Heartbeat: extends the lease once more than half of it has passed (doc 04 §4.1 step 3).</summary>
    private async Task RenewIfDueAsync(PublishJob job, Lease lease, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (lease.Until - now > Options.LeaseDuration / 2)
        {
            return;
        }

        var until = now + Options.LeaseDuration;
        await Guarded(store.RenewLeaseAsync(job, lease.Token, now, until, ct)).ConfigureAwait(false);
        lease.Until = until;
    }

    /// <summary>A conditional single write on the job: a failed condition means this claim lost the job.</summary>
    private static async Task Guarded(Task write)
    {
        try
        {
            await write.ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            throw new LeaseLostException();
        }
    }

    private async Task FinishAsync(PublishJob job, Lease lease, string status, IReadOnlyList<PublishError> errors, CancellationToken ct)
    {
        try
        {
            await store.FinishAsync(job, lease.Token, status, errors, clock.GetUtcNow(), ct).ConfigureAwait(false);
        }
        catch (TransactionCanceledException rejected) when (Failed(rejected.CancellationReasons ?? [], 0))
        {
            throw new LeaseLostException();
        }

        var codes = string.Join(',', errors.Select(e => e.Code));
        LogFinished(logger, job.Id, status, codes);
    }

    /// <summary>False if this claim no longer holds the job (taken over, or already committed): nothing was changed.</summary>
    private async Task<bool> TryFinishAsync(PublishJob job, Lease lease, string status, IReadOnlyList<PublishError> errors, CancellationToken ct)
    {
        try
        {
            await FinishAsync(job, lease, status, errors, ct).ConfigureAwait(false);
            return true;
        }
        catch (LeaseLostException)
        {
            LogLeaseLost(logger, job.Id);
            return false;
        }
    }

    private static bool Failed(List<CancellationReason> reasons, int index) =>
        index >= 0 && index < reasons.Count && reasons[index].Code == "ConditionalCheckFailed";

    /// <summary>Faults worth a retry. Anything else (a defect, a crash) keeps the lease and lets it expire.</summary>
    private static bool IsTransient(Exception e) =>
        PublishFaults.IsTransient(e) || e is FencedCommitUncertainException;

    private static string FinalMessage(string code) => code switch
    {
        PublishErrorCodes.TenantNotActive => "This business isn't active, so nothing was published or changed.",
        PublishErrorCodes.TenantStatusUnverified => "Publishing couldn't confirm that this business is active. Please try again.",
        PublishErrorCodes.PublicationChanged => "What is live for this menu changed in the meantime. Check the current version and try again.",
        PublishErrorCodes.VersionUnavailable => "The stored content of that version is no longer available, so it can't be restored.",
        _ => "Publishing failed after several attempts. Please try again.",
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publish job {JobId} not found; acknowledged")]
    private static partial void LogJobMissing(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Publish job {JobId} is already {Status}; redelivery acknowledged")]
    private static partial void LogAlreadyDone(ILogger logger, Guid jobId, string status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publish job {JobId} lost its lease to another claim; stopping")]
    private static partial void LogLeaseLost(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Publish job {JobId} committed for menu {MenuId}")]
    private static partial void LogCommitted(ILogger logger, Guid jobId, Guid menuId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Publish job {JobId} unchanged (live version {PublishNumber})")]
    private static partial void LogUnchanged(ILogger logger, Guid jobId, long publishNumber);

    [LoggerMessage(Level = LogLevel.Information, Message = "Publish job {JobId} ended {Status} {Codes}")]
    private static partial void LogFinished(ILogger logger, Guid jobId, string status, string codes);

    [LoggerMessage(Level = LogLevel.Error, Message = "Publish job {JobId} failed: {Code}")]
    private static partial void LogFailed(ILogger logger, Guid jobId, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publish job {JobId} committed, but the tenant status re-check could not be written; a new message retries it")]
    private static partial void LogRecheckPending(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Publish job {JobId}: pending tenant status re-check written")]
    private static partial void LogRecheckRetried(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publish job {JobId}: the business's status changed during the build (suspended and reactivated); nothing committed, building again")]
    private static partial void LogStatusChanged(ILogger logger, Guid jobId);
}
