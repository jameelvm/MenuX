using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

public enum FencedCommitOutcome
{
    /// <summary>The commit ran while the tenant was active and its status row stayed locked throughout.</summary>
    Committed,

    /// <summary>The tenant isn't active (or doesn't exist): nothing was committed. Job → FAILED <c>tenant_not_active</c>.</summary>
    TenantNotActive,

    /// <summary>The status couldn't be read or locked: nothing was committed. Retry, then FAILED <c>tenant_status_unverified</c>.</summary>
    TenantStatusUnverified,

    /// <summary>
    /// The commit call returned (it may well have taken effect), but the status lock was lost before it
    /// finished, so a suspension may have landed first. A status re-check was requested (see
    /// <see cref="FencedCommitResult{T}.RecheckRequested"/>); the suspension takedown (slice 5c) corrects the
    /// public state if the tenant is no longer active.
    /// </summary>
    CommittedLockLost,
}

/// <summary>Result of <see cref="TenantFencedCommit.RunAsync{T}"/>.</summary>
public sealed record FencedCommitResult<T>(
    FencedCommitOutcome Outcome, T? Value, TenantStatusSnapshot? Status, string? Reason, bool RecheckRequested);

/// <summary>
/// The commit failed <b>and</b> the status lock was lost: whether the commit took effect is unknown (D5-11
/// "uncertain commit outcome"), and it may have landed after a status change. The commit's exception is the
/// <see cref="Exception.InnerException"/>.
/// </summary>
public sealed class FencedCommitUncertainException : Exception
{
    public FencedCommitUncertainException()
    {
    }

    public FencedCommitUncertainException(string message)
        : base(message)
    {
    }

    public FencedCommitUncertainException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public FencedCommitUncertainException(Exception commitError, string? reason, bool recheckRequested)
        : base($"The publish commit failed and the tenant status lock was lost ({reason}); its outcome is unknown.", commitError)
    {
        Reason = reason;
        RecheckRequested = recheckRequested;
    }

    public string? Reason { get; }

    /// <summary>False if the re-check couldn't be written; if the commit took effect, the caller retries it through a new message.</summary>
    public bool RecheckRequested { get; }
}

/// <summary>
/// The publish commit's tenant-status fence (D5-7, slice 5a; used by the commit in slice 5c): runs the DynamoDB
/// commit inside <see cref="ITenancyApi.RunWhileTenantActiveAsync{T}"/> and, whenever the lock was lost while
/// the commit ran, requests a tenant status re-check so the suspension takedown re-evaluates the tenant.
/// <list type="bullet">
/// <item>A lost lock never means "not committed": the commit may have succeeded, possibly after a suspension.</item>
/// <item>If the re-check can't be written (PostgreSQL down), <c>RecheckRequested</c> is false: the caller
/// retries it through a new message (<c>recheckPending</c>); the takedown reconciler is the last line (slice 5c).</item>
/// </list>
/// </summary>
public sealed partial class TenantFencedCommit(ITenancyApi tenancy, ILogger<TenantFencedCommit> logger)
{
    public const string RecheckReason = "publish_commit_lock_lost";

    public async Task<FencedCommitResult<T>> RunAsync<T>(
        Guid tenantId, Func<TenantStatusSnapshot, CancellationToken, Task<T>> commit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commit);
        TenantFenceResult<T> fence;
        try
        {
            fence = await tenancy.RunWhileTenantActiveAsync(tenantId, commit, cancellationToken).ConfigureAwait(false);
        }
        catch (TenantFenceLockLostException lost)
        {
            var requested = await RequestRecheckAsync(tenantId, lost.Reason).ConfigureAwait(false);
            throw new FencedCommitUncertainException(lost.InnerException!, lost.Reason, requested);
        }

        switch (fence.Outcome)
        {
            case TenantFenceOutcome.Completed:
                return new(FencedCommitOutcome.Committed, fence.Value, fence.Status, null, RecheckRequested: false);
            case TenantFenceOutcome.NotActive:
                return new(FencedCommitOutcome.TenantNotActive, default, fence.Status, fence.Reason, RecheckRequested: false);
            case TenantFenceOutcome.Unverified:
                return new(FencedCommitOutcome.TenantStatusUnverified, default, null, fence.Reason, RecheckRequested: false);
            case TenantFenceOutcome.CompletedLockLost:
                var requested = await RequestRecheckAsync(tenantId, fence.Reason).ConfigureAwait(false);
                return new(FencedCommitOutcome.CommittedLockLost, fence.Value, fence.Status, fence.Reason, requested);
            default:
                throw new InvalidOperationException($"Unexpected fence outcome {fence.Outcome}.");
        }
    }

    private async Task<bool> RequestRecheckAsync(Guid tenantId, string? reason)
    {
        LogLockLost(logger, tenantId, reason);
        try
        {
            // Not cancellable: once the lock is lost, the re-check is what makes the outcome safe.
            return await tenancy.RequestTenantStatusRecheckAsync(tenantId, RecheckReason, CancellationToken.None).ConfigureAwait(false) is not null;
        }
#pragma warning disable CA1031 // Any failure means "not requested"; the caller retries it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogRecheckFailed(logger, ex, tenantId);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant status lock for {TenantId} was lost during the publish commit ({Reason}); requesting a status re-check")]
    private static partial void LogLockLost(ILogger logger, Guid tenantId, string? reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Tenant status re-check for {TenantId} could not be written; the job must retry it")]
    private static partial void LogRecheckFailed(ILogger logger, Exception exception, Guid tenantId);
}
