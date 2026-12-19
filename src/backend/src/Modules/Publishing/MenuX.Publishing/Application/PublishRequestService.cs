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

    /// <summary>503: the draft or the lock kept changing during the request; nothing was written.</summary>
    Unavailable,
}

public sealed record PublishRequestResult(
    PublishRequestOutcome Outcome, PublishJob? Job = null, IDictionary<string, string[]>? Errors = null, long? CurrentVersion = null, Guid? ActiveJobId = null);

/// <summary>
/// <c>POST /menus/{id}/publish</c> (doc 04 §4.1; D5-11, D5-18). Answer order — specific to this request,
/// separate from D5-8's order for draft edits: (1) <c>menu.publish</c> → 403 (endpoint) · (2) key or body
/// invalid → 400 · (3) idempotent replay → 200, or 422 · (4) menu not found → 404 · (5) location scope over
/// the draft's and the live locations → 403, then tenant active (fresh) → 403 / 503 · (6) stale
/// <c>expectedDraftVersion</c> → 409 · (7) another job active → 409, except the same type and draft version →
/// 200 with that job, its key stored. [D] An archived menu is 400 before (6): archived menus are read-only
/// and a live menu must be unpublished before it is archived (doc 04 §4.1). Every refusal writes nothing.
/// </summary>
public sealed partial class PublishRequestService(
    PublishingStore store, IMenuPublishSourceApi menus, ITenancyApi tenancy, ITenantContext tenant, IAuditLog audit, TimeProvider clock)
{
    /// <summary>Attempts when the request transaction collides with a concurrent request or job end.</summary>
    internal const int MaxAttempts = 3;

    public async Task<PublishRequestResult> RequestAsync(Guid menuId, string? idempotencyKey, long? expectedDraftVersion, CancellationToken ct)
    {
        // (2) The request itself.
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (idempotencyKey is null || !KeyPattern().IsMatch(idempotencyKey))
        {
            errors["Idempotency-Key"] = ["Required header: 8–64 characters, letters, digits, '-' or '_'."];
        }

        if (expectedDraftVersion is not long expected || expected < 1)
        {
            errors["expectedDraftVersion"] = ["Required: the draft version you are publishing."];
            expected = 0;
        }

        if (errors.Count > 0)
        {
            return new(PublishRequestOutcome.Invalid, Errors: errors);
        }

        var key = idempotencyKey!;
        var userId = tenant.UserId ?? throw new InvalidOperationException("A publish request needs a user.");
        var hash = RequestHash(JobTypes.Publish, menuId, expected);

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var now = clock.GetUtcNow();

            // (3) Replay before 404, so a retried click still gets its job.
            if (await ReplayAsync(menuId, key, userId, hash, now, ct).ConfigureAwait(false) is { } replay)
            {
                return replay;
            }

            // (4)
            var read = await menus.ReadHeaderForPublishAsync(menuId, ct).ConfigureAwait(false);
            if (read.Outcome == MenuPublishSourceOutcome.NotFound)
            {
                return new(PublishRequestOutcome.NotFound);
            }

            if (read.Outcome != MenuPublishSourceOutcome.Found)
            {
                return new(PublishRequestOutcome.Unavailable);
            }

            var header = read.Header!;

            // (5) Scope over the draft's and the live locations (D5-8): a limited member can't take a menu off
            // or onto locations outside their scope.
            var current = await store.GetCurrentAsync(menuId, ct).ConfigureAwait(false);
            if (!tenant.CanAccessAllLocations(header.LocationIds)
                || (current is { LocationIds.Count: > 0 } && !tenant.CanAccessAllLocations(current.LocationIds)))
            {
                return new(PublishRequestOutcome.Forbidden);
            }

            TenantStatusSnapshot? status;
            try
            {
                status = await tenancy.GetTenantStatusAsync(store.TenantId, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is DbException or TimeoutException)
            {
                return new(PublishRequestOutcome.TenantStatusUnavailable);
            }

            if (status?.Status != TenantStatuses.Active)
            {
                return new(PublishRequestOutcome.TenantNotActive);
            }

            if (header.Status == MenuPublishStatuses.Archived)
            {
                return new(PublishRequestOutcome.Invalid, Errors: new Dictionary<string, string[]>
                {
                    ["menu"] = ["Archived menus can't be published; restore the menu first."],
                });
            }

            // (6)
            if (header.DraftVersion != expected)
            {
                return new(PublishRequestOutcome.VersionConflict, CurrentVersion: header.DraftVersion);
            }

            // (7)
            var job = new PublishJob(
                Guid.CreateVersion7(), menuId, JobTypes.Publish, JobStatuses.Requested, expected,
                SourceChangeSeq: null, ExpectedRevision: null, LeaseToken: null, LeaseUntil: null, Attempt: 0, Errors: [],
                PublishNumber: null, AffectedLocations: [], AwaitVersions: null, userId, now, now);
            try
            {
                await store.RequestPublishAsync(job, key, hash, now, ct).ConfigureAwait(false);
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
                    continue; // transaction conflict: try again with fresh reads
                }

                var active = await store.GetActiveJobAsync(menuId, ct).ConfigureAwait(false);
                if (active is null)
                {
                    continue; // the other job just ended
                }

                if (active.Type != JobTypes.Publish || active.DraftVersion != expected)
                {
                    return new(PublishRequestOutcome.InProgress, ActiveJobId: active.JobId);
                }

                // Joined (D5-18): store this key for the active job, so a later retry with it gets the same job.
                try
                {
                    await store.StoreJoinedKeyAsync(menuId, key, active.JobId, userId, expected, hash, now, ct).ConfigureAwait(false);
                }
                catch (ConditionalCheckFailedException)
                {
                    continue; // the same key was stored concurrently: answer as a replay
                }

                var joined = await store.GetJobAsync(menuId, active.JobId, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Active job {active.JobId} has no job item.");
                return new(PublishRequestOutcome.Existing, joined);
            }

            await audit.RecordAsync(new AuditEntry(
                "menu.publish_requested", "menu", menuId.ToString(),
                new Dictionary<string, string?> { ["jobId"] = job.Id.ToString(), ["draftVersion"] = expected.ToString(System.Globalization.CultureInfo.InvariantCulture) }),
                ct).ConfigureAwait(false);
            return new(PublishRequestOutcome.Accepted, job);
        }

        return new(PublishRequestOutcome.Unavailable);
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

    /// <summary>SHA-256 of the operation, menu and draft version: the same key with another request is a reuse (D5-11).</summary>
    public static string RequestHash(string type, Guid menuId, long draftVersion) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{type}|{menuId:D}|{draftVersion}")));

    private static bool Failed(List<CancellationReason> reasons, int index) =>
        index < reasons.Count && reasons[index].Code == "ConditionalCheckFailed";

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}
