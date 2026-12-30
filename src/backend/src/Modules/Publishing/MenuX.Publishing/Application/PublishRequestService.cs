using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Amazon.DynamoDBv2.Model;
using MenuX.Audit.Contracts;
using MenuX.Infrastructure.Tenancy;
using MenuX.Infrastructure.Web;
using MenuX.Menus.Contracts;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;

namespace MenuX.Publishing.Application;

public enum PublishRequestOutcome
{
    /// <summary>202: a new job.</summary>
    Accepted,

    /// <summary>200: an idempotent replay, or the active job of the same type and draft version (joined).</summary>
    Existing,

    /// <summary>400: missing or malformed key or body, or an archived menu ([D]).</summary>
    Invalid,

    /// <summary>422 <c>idempotency_key_reused</c>.</summary>
    KeyReused,

    NotFound,

    /// <summary>403: outside the member's location scope (draft or live locations).</summary>
    Forbidden,

    /// <summary>403 <c>tenant_not_active</c> (fresh read).</summary>
    TenantNotActive,

    /// <summary>503 <c>tenant_status_unavailable</c>: the tenant status couldn't be read (fail closed).</summary>
    TenantStatusUnavailable,

    /// <summary>409 <c>version_conflict</c>.</summary>
    VersionConflict,

    /// <summary>409 <c>publishing_in_progress</c>: another job is active.</summary>
    InProgress,

    /// <summary>404 <c>version_not_found</c>: the menu has no published version with that number.</summary>
    VersionNotFound,

    /// <summary>409 <c>version_cleaned_up</c>: an old version whose content was cleaned up (D5-5).</summary>
    VersionCleanedUp,

    /// <summary>409 <c>publication_changed</c>: what is live changed since the member loaded it (D6-1).</summary>
    PublicationChanged,

    /// <summary>409 <c>menu_not_live</c>: there is nothing to take offline.</summary>
    NotLive,

    /// <summary>409 <c>version_already_live</c>: guests already see that version (D6-3).</summary>
    AlreadyLive,

    /// <summary>409 <c>menu_being_archived</c>: an archive of this draft version came first (D6-6).</summary>
    BeingArchived,

    /// <summary>503: the draft or the lock kept changing during the request; nothing was written.</summary>
    Unavailable,
}

public sealed record PublishRequestResult(
    PublishRequestOutcome Outcome, PublishJob? Job = null, IDictionary<string, string[]>? Errors = null, long? CurrentVersion = null, Guid? ActiveJobId = null,
    long? CurrentRevision = null);

/// <summary>
/// The publish, rollback and unpublish requests (doc 04 §4.1; D5-11, D5-18, D6-1…D6-6). They share the lock, the
/// job, the idempotency rules and the answer order: (1) <c>menu.publish</c> → 403 (endpoint) · (2) key or body
/// invalid → 400 · (3) idempotent replay → 200, or 422 · (4) menu (or version to restore) not found → 404 ·
/// (5) location scope → 403, then tenant active (fresh) → 403 / 503 · (6) [D] archived menu → 400 (not for an
/// unpublish), then stale <c>expectedDraftVersion</c> or <c>expectedPointerRevision</c> → 409 · (7) another job
/// active → 409, except the same request → 200 with that job, its key stored. Every refusal writes nothing.
/// </summary>
public sealed partial class PublishRequestService(
    PublishingStore store, IMenuPublishSourceApi menus, ITenancyApi tenancy, ITenantContext tenant, IAuditLog audit, TimeProvider clock)
{
    /// <summary>Attempts when the request transaction collides with a concurrent request or job end.</summary>
    internal const int MaxAttempts = 3;

    /// <summary>Steps (4)–(6): a refusal, or the draft version the menu must still be open at (null: not checked).</summary>
    private sealed record Check(PublishRequestResult? Refusal, long? OpenAtDraftVersion = null)
    {
        public static implicit operator Check(PublishRequestResult refusal) => new(refusal);
    }

    /// <summary>What a request wants; the same values again are the same request (idempotency, joining).</summary>
    private sealed record Wanted(string Type, string AuditAction, string Hash, long? DraftVersion = null, long? ExpectedRevision = null, long? Target = null);

    public Task<PublishRequestResult> RequestAsync(Guid menuId, string? idempotencyKey, long? expectedDraftVersion, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var expected = Positive(expectedDraftVersion, "expectedDraftVersion", "Required: the draft version you are publishing.", errors);
        return SubmitAsync(menuId, idempotencyKey, errors,
            new Wanted(JobTypes.Publish, "menu.publish_requested", RequestHash(JobTypes.Publish, menuId, expected), DraftVersion: expected),
            () => CheckPublishAsync(menuId, expected, ct), ct);
    }

    /// <summary>Goes back to <paramref name="publishNumber"/>; <paramref name="expectedPointerRevision"/> is the publication the member saw.</summary>
    public Task<PublishRequestResult> RequestRollbackAsync(
        Guid menuId, string? idempotencyKey, long? publishNumber, long? expectedPointerRevision, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var target = Positive(publishNumber, "publishNumber", "Required: the published version to restore.", errors);
        var revision = Positive(expectedPointerRevision, "expectedPointerRevision", RevisionRequired, errors);
        return SubmitAsync(menuId, idempotencyKey, errors,
            new Wanted(JobTypes.Rollback, "menu.rollback_requested", RequestHash(JobTypes.Rollback, menuId, target, revision), ExpectedRevision: revision, Target: target),
            () => CheckRollbackAsync(menuId, target, revision, ct), ct);
    }

    /// <summary>Takes the menu offline at every location.</summary>
    public Task<PublishRequestResult> RequestUnpublishAsync(Guid menuId, string? idempotencyKey, long? expectedPointerRevision, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var revision = Positive(expectedPointerRevision, "expectedPointerRevision", RevisionRequired, errors);
        return SubmitAsync(menuId, idempotencyKey, errors,
            new Wanted(JobTypes.Unpublish, "menu.unpublish_requested", RequestHash(JobTypes.Unpublish, menuId, revision), ExpectedRevision: revision),
            () => CheckUnpublishAsync(menuId, revision, ct), ct);
    }

    private const string RevisionRequired = "Required: the pointerRevision of the publication you are changing.";

    private static long Positive(long? value, string name, string message, Dictionary<string, string[]> errors)
    {
        if (value is long given && given >= 1)
        {
            return given;
        }

        errors[name] = [message];
        return 0;
    }

    // ---------------------------------------------------------------- steps (4)–(6) per operation

    private async Task<Check> CheckPublishAsync(Guid menuId, long expectedDraftVersion, CancellationToken ct)
    {
        var read = await menus.ReadHeaderForPublishAsync(menuId, ct).ConfigureAwait(false);
        if (read.Outcome != MenuPublishSourceOutcome.Found)
        {
            return NotFoundOrUnstable(read.Outcome);
        }

        // (5) Scope over the draft's and the live locations (D5-8): a limited member can't take a menu off
        // or onto locations outside their scope.
        var header = read.Header!;
        var current = await store.GetCurrentAsync(menuId, ct).ConfigureAwait(false);
        if (!tenant.CanAccessAllLocations(header.LocationIds)
            || (current is { LocationIds.Count: > 0 } && !tenant.CanAccessAllLocations(current.LocationIds)))
        {
            return new PublishRequestResult(PublishRequestOutcome.Forbidden);
        }

        if (await TenantRefusalAsync(ct).ConfigureAwait(false) is { } inactive)
        {
            return inactive;
        }

        if (header.Status == MenuPublishStatuses.Archived)
        {
            return Archived();
        }

        return header.DraftVersion != expectedDraftVersion
            ? new PublishRequestResult(PublishRequestOutcome.VersionConflict, CurrentVersion: header.DraftVersion)
            : new Check(null, header.DraftVersion);
    }

    private async Task<Check> CheckRollbackAsync(Guid menuId, long target, long expectedRevision, CancellationToken ct)
    {
        var read = await menus.ReadHeaderForPublishAsync(menuId, ct).ConfigureAwait(false);
        if (read.Outcome != MenuPublishSourceOutcome.Found)
        {
            return NotFoundOrUnstable(read.Outcome);
        }

        var current = await store.GetCurrentAsync(menuId, ct).ConfigureAwait(false);
        var version = await store.GetVersionAsync(menuId, target, ct).ConfigureAwait(false);
        if (current is null || version is null)
        {
            return new PublishRequestResult(PublishRequestOutcome.VersionNotFound);
        }

        // (5) D6-2: every location it is live at now and every location of the old version (none = tenant-wide, D5-8).
        if (!tenant.CanAccessAllLocations(version.LocationIds)
            || (current.Status == PointerStatuses.Live && !tenant.CanAccessAllLocations(current.LocationIds)))
        {
            return new PublishRequestResult(PublishRequestOutcome.Forbidden);
        }

        if (await TenantRefusalAsync(ct).ConfigureAwait(false) is { } inactive)
        {
            return inactive;
        }

        if (read.Header!.Status == MenuPublishStatuses.Archived)
        {
            return Archived();
        }

        if (current.PointerRevision != expectedRevision)
        {
            return new PublishRequestResult(PublishRequestOutcome.PublicationChanged, CurrentRevision: current.PointerRevision);
        }

        if (version.PurgedAt is not null)
        {
            return new PublishRequestResult(PublishRequestOutcome.VersionCleanedUp);
        }

        // D6-3: the live version itself, or [D] another version that guests couldn't tell from it.
        return current.Status == PointerStatuses.Live
            && (current.PublishNumber == target
                || (current.Checksum == version.Checksum && current.Schedule == version.Schedule
                    && current.LocationIds.Order().SequenceEqual(version.LocationIds.Order())))
            ? new PublishRequestResult(PublishRequestOutcome.AlreadyLive)
            : new Check(null, read.Header.DraftVersion);
    }

    private async Task<Check> CheckUnpublishAsync(Guid menuId, long expectedRevision, CancellationToken ct)
    {
        // Only whether the menu exists: edits in progress, or an archived menu, must not keep it online.
        if ((await menus.ReadHeaderForPublishAsync(menuId, ct).ConfigureAwait(false)).Outcome == MenuPublishSourceOutcome.NotFound)
        {
            return new PublishRequestResult(PublishRequestOutcome.NotFound);
        }

        var current = await store.GetCurrentAsync(menuId, ct).ConfigureAwait(false);
        if (current?.Status == PointerStatuses.Live && !tenant.CanAccessAllLocations(current.LocationIds))
        {
            return new PublishRequestResult(PublishRequestOutcome.Forbidden);
        }

        if (await TenantRefusalAsync(ct).ConfigureAwait(false) is { } inactive)
        {
            return inactive;
        }

        if (current is not null && current.PointerRevision != expectedRevision)
        {
            return new PublishRequestResult(PublishRequestOutcome.PublicationChanged, CurrentRevision: current.PointerRevision);
        }

        return current?.Status == PointerStatuses.Live ? new Check(null) : new PublishRequestResult(PublishRequestOutcome.NotLive);
    }

    private static PublishRequestResult NotFoundOrUnstable(MenuPublishSourceOutcome outcome) =>
        new(outcome == MenuPublishSourceOutcome.NotFound ? PublishRequestOutcome.NotFound : PublishRequestOutcome.Unavailable);

    private static PublishRequestResult Archived() => new(PublishRequestOutcome.Invalid, Errors: new Dictionary<string, string[]>
    {
        ["menu"] = ["Archived menus can't be published; restore the menu first."],
    });

    /// <summary>The tenant status, read fresh from PostgreSQL (D5-7); null if the tenant is active.</summary>
    private async Task<PublishRequestResult?> TenantRefusalAsync(CancellationToken ct)
    {
        try
        {
            var status = await tenancy.GetTenantStatusAsync(store.TenantId, ct).ConfigureAwait(false);
            return status?.Status == TenantStatuses.Active ? null : new(PublishRequestOutcome.TenantNotActive);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            return new(PublishRequestOutcome.TenantStatusUnavailable);
        }
    }

    // ---------------------------------------------------------------- shared by every operation

    private async Task<PublishRequestResult> SubmitAsync(
        Guid menuId, string? idempotencyKey, Dictionary<string, string[]> errors, Wanted wanted, Func<Task<Check>> checkAsync, CancellationToken ct)
    {
        // (2) The request itself.
        if (idempotencyKey is null || !KeyPattern().IsMatch(idempotencyKey))
        {
            errors["Idempotency-Key"] = ["Required header: 8–64 characters, letters, digits, '-' or '_'."];
        }

        if (errors.Count > 0)
        {
            return new(PublishRequestOutcome.Invalid, Errors: errors);
        }

        var key = idempotencyKey!;
        var userId = tenant.UserId ?? throw new InvalidOperationException("A publish request needs a user.");
        var archiving = false;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var now = clock.GetUtcNow();

            // (3) Replay before 404, so a retried click still gets its job.
            if (await ReplayAsync(menuId, key, userId, wanted.Hash, now, ct).ConfigureAwait(false) is { } replay)
            {
                return replay;
            }

            // (4)–(6)
            var check = await checkAsync().ConfigureAwait(false);
            if (check.Refusal is { } refusal)
            {
                return refusal;
            }

            // (7)
            var job = new PublishJob(
                Guid.CreateVersion7(), menuId, wanted.Type, JobStatuses.Requested, wanted.DraftVersion,
                SourceChangeSeq: null, wanted.ExpectedRevision, LeaseToken: null, LeaseUntil: null, Attempt: 0, Errors: [],
                PublishNumber: null, AffectedLocations: [], AwaitVersions: null, userId, now, now, wanted.Target);
            try
            {
                await store.RequestJobAsync(job, key, wanted.Hash, check.OpenAtDraftVersion, now, ct).ConfigureAwait(false);
            }
            catch (TransactionCanceledException e)
            {
                var reasons = e.CancellationReasons ?? [];
                if (Failed(reasons, 2))
                {
                    continue; // the key was stored concurrently: answer as a replay
                }

                if (!Failed(reasons, 0))
                {
                    // An archive, another commit or a transaction conflict: try again with fresh reads, which say what changed.
                    archiving = check.OpenAtDraftVersion is not null && Failed(reasons, reasons.Count - 1);
                    continue;
                }

                var active = await store.GetActiveJobAsync(menuId, ct).ConfigureAwait(false);
                if (active is null)
                {
                    continue; // the other job just ended
                }

                if (active.Type == JobTypes.Cleanup)
                {
                    await Task.Delay(PublishingStore.CleanupWait, ct).ConfigureAwait(false);
                    continue; // the cleanup of old versions needs only a moment
                }

                var joined = await store.GetJobAsync(menuId, active.JobId, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Active job {active.JobId} has no job item.");
                if (active.Type != wanted.Type || active.DraftVersion != wanted.DraftVersion || active.TargetPublishNumber != wanted.Target
                    || (wanted.ExpectedRevision is not null && joined.ExpectedRevision != wanted.ExpectedRevision))
                {
                    return new(PublishRequestOutcome.InProgress, ActiveJobId: active.JobId);
                }

                // Joined (D5-18): store this key for the active job, so a later retry with it gets the same job.
                try
                {
                    await store.StoreJoinedKeyAsync(menuId, key, active.JobId, userId, wanted.DraftVersion, wanted.Hash, now, ct).ConfigureAwait(false);
                }
                catch (ConditionalCheckFailedException)
                {
                    continue; // the same key was stored concurrently: answer as a replay
                }

                return new(PublishRequestOutcome.Existing, joined);
            }

            var details = new Dictionary<string, string?> { ["jobId"] = job.Id.ToString() };
            AddNumber(details, "draftVersion", wanted.DraftVersion);
            AddNumber(details, "publishNumber", wanted.Target);
            await audit.RecordAsync(new AuditEntry(wanted.AuditAction, "menu", menuId.ToString(), details), ct).ConfigureAwait(false);
            return new(PublishRequestOutcome.Accepted, job);
        }

        return new(archiving ? PublishRequestOutcome.BeingArchived : PublishRequestOutcome.Unavailable);
    }

    private static void AddNumber(Dictionary<string, string?> details, string name, long? value)
    {
        if (value is long number)
        {
            details[name] = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>(3): an unexpired key → its job for the same user and request (any state), otherwise 422.</summary>
    private async Task<PublishRequestResult?> ReplayAsync(Guid menuId, string key, Guid userId, string hash, DateTimeOffset now, CancellationToken ct)
    {
        var record = await store.GetIdempotencyAsync(menuId, key, ct).ConfigureAwait(false);
        if (record is null || record.ExpiresAt < now)
        {
            return null; // expired keys are replaced by the conditional put, whether or not TTL removed them
        }

        if (record.UserId != userId || record.RequestHash != hash)
        {
            return new(PublishRequestOutcome.KeyReused);
        }

        var job = await store.GetJobAsync(menuId, record.JobId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Idempotency key refers to missing job {record.JobId}.");
        return new(PublishRequestOutcome.Existing, job);
    }

    /// <summary>SHA-256 of the operation, the menu and the versions in the request: the same key with another request is a reuse (D5-11).</summary>
    public static string RequestHash(string type, Guid menuId, params long[] versions) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{type}|{menuId:D}|{string.Join('|', versions)}")));

    private static bool Failed(List<CancellationReason> reasons, int index) =>
        index < reasons.Count && reasons[index].Code == "ConditionalCheckFailed";

    [GeneratedRegex(@"^[A-Za-z0-9_-]{8,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}
