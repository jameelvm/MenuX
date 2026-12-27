namespace MenuX.Tenancy.Contracts;

/// <summary>
/// A tenant's lifecycle and commercial state. Commercial fields mirror the future billing records
/// (U7: billing deferred; plan_key + static limits). ASSUMPTION: no trial duration, pricing or access
/// rules are defined yet; they are finalised in the billing phase.
/// </summary>
public sealed record TenantState(
    Guid TenantId, string Status, string PlanKey, string SubscriptionStatus, DateTimeOffset? TrialEndsAt);

/// <summary>The selected tenant's market settings, which other modules use as defaults (ADR-19).</summary>
public sealed record TenantProfile(
    Guid TenantId, string MarketPack, string Currency, string DefaultLanguage, IReadOnlyList<string> SupportedLanguages);

/// <summary>Tenant lifecycle statuses (<c>tenancy.tenants.status</c>).</summary>
public static class TenantStatuses
{
    public const string Pending = "pending";
    public const string Active = "active";
    public const string Suspended = "suspended";
    public const string PendingDeletion = "pending_deletion";
    public const string Deleting = "deleting";
    public const string Deleted = "deleted";
}

/// <summary>
/// The authoritative tenant status and its <c>status_version</c> (D5-7): the version increases on every
/// status change, from any code path (database trigger). <see cref="PreviousStatus"/> is the status before the
/// last change (null for a new tenant, or one not changed since slice 6c); set by the same trigger.
/// </summary>
public sealed record TenantStatusSnapshot(Guid TenantId, string Status, long StatusVersion, string? PreviousStatus = null)
{
    public bool IsActive => Status == TenantStatuses.Active;

    /// <summary>
    /// The last status change made a blocked business active again (D6-12, D6-13): from <c>suspended</c>, or from
    /// <c>pending_deletion</c> (a cancelled deletion). Catalog events are dropped while a business isn't active, so its
    /// menus are marked "unpublished changes" once for this <see cref="StatusVersion"/>. Not for a new business.
    /// </summary>
    public bool IsReactivated => IsActive && PreviousStatus is TenantStatuses.Suspended or TenantStatuses.PendingDeletion;

    /// <summary>The tenant's data is being, or has been, purged: nothing may be written for it any more (doc 07 §7.3).</summary>
    public bool IsDeletingOrDeleted => Status is TenantStatuses.Deleting or TenantStatuses.Deleted;
}

/// <summary>
/// Everything a location's public manifest takes from Tenancy (D5-18, D5-19), read in one statement.
/// <see cref="LocationStatus"/>, <see cref="TimeZone"/> and <see cref="LocationName"/> are null if the tenant has no such
/// location. The names, tax setting and price note are shown to guests (D7-9, D7-14).
/// </summary>
public sealed record PublicLocationState(
    TenantStatusSnapshot Tenant, string MarketPack, string DefaultLanguage, IReadOnlyList<string> SupportedLanguages,
    string? LocationStatus, string? TimeZone, string BusinessName, string? LocationName, LocationPriceDisplay PriceDisplay)
{
    /// <summary>Guests may see menus here: the tenant and the location are both active.</summary>
    public bool IsAvailable => Tenant.IsActive && LocationStatus == "active";
}

/// <summary>The API host's short cache of tenant states; a server forgets an entry when it changes the status itself.</summary>
public interface ITenantStateCache
{
    void Forget(Guid tenantId);
}

/// <summary>Events written by the Tenancy module (queue <c>events</c>).</summary>
public static class TenancyEvents
{
    /// <summary>
    /// Written by a database trigger in the same transaction as every status change (D5-7), and on request as
    /// a re-check (<see cref="ITenancyApi.RequestTenantStatusRecheckAsync"/>). Consumers re-read the status.
    /// </summary>
    public const string TenantStatusChanged = "tenancy.tenant_status_changed";

    /// <summary>
    /// Written by a database trigger in the same transaction as every change of a location's status, time
    /// zone, name, tax setting or price note (D5-19 (5), D6-14, D7-14). Consumers re-read the location.
    /// </summary>
    public const string LocationChanged = "tenancy.location_changed";

    /// <summary>
    /// Written by a database trigger in the same transaction as every change of the tenant's market pack, default
    /// language, languages or name (D6-14, D7-14), which every public manifest lists. Consumers re-read the tenant.
    /// </summary>
    public const string TenantProfileChanged = "tenancy.tenant_profile_changed";
}

/// <summary>The slugs in a location's public address <c>/m/{TenantSlug}/{LocationSlug}</c> (slice 6e).</summary>
public sealed record LocationRoute(Guid TenantId, Guid LocationId, string TenantSlug, string LocationSlug);

/// <summary>Payload of <see cref="TenancyEvents.LocationChanged"/> (identifiers only).</summary>
public sealed record LocationChangedEvent(Guid TenantId, Guid LocationId);

/// <summary>Payload of <see cref="TenancyEvents.TenantProfileChanged"/> (identifiers only).</summary>
public sealed record TenantProfileChangedEvent(Guid TenantId);

/// <summary>One location of a tenant and what its public manifest takes from Tenancy (slice 6c).</summary>
public sealed record PublicLocationEntry(Guid LocationId, PublicLocationState State);

/// <summary>
/// Payload of <see cref="TenancyEvents.TenantStatusChanged"/>. <see cref="RecheckReason"/> is set when the
/// event is a re-check request rather than a status change (the status and version are then the current ones).
/// </summary>
public sealed record TenantStatusChangedEvent(Guid TenantId, string Status, long StatusVersion, string? RecheckReason = null);

public enum TenantFenceOutcome
{
    /// <summary>The tenant was active and the action ran while its status row was locked.</summary>
    Completed,

    /// <summary>The tenant doesn't exist or isn't active; the action didn't run.</summary>
    NotActive,

    /// <summary>The status couldn't be read or locked (database error, lock timeout); the action didn't run. Fail closed.</summary>
    Unverified,

    /// <summary>
    /// The action ran and returned <see cref="TenantFenceResult{T}.Value"/>, but the PostgreSQL session that held
    /// the lock was lost before the action finished (session terminated, hold-time limit, network). A status
    /// change may have committed <b>before</b> the action's effect. This says nothing about the action's own
    /// outcome: a DynamoDB commit may have succeeded. The caller must request a tenant status re-check.
    /// </summary>
    CompletedLockLost,
}

/// <summary>
/// Result of <see cref="ITenancyApi.RunWhileTenantActiveAsync{T}"/>; <see cref="Value"/> only when
/// <see cref="TenantFenceOutcome.Completed"/> or <see cref="TenantFenceOutcome.CompletedLockLost"/>.
/// </summary>
public sealed record TenantFenceResult<T>(TenantFenceOutcome Outcome, TenantStatusSnapshot? Status, T? Value, string? Reason);

/// <summary>
/// The fenced action threw <b>and</b> the lock was lost before it finished: the action's outcome is unknown
/// (a DynamoDB commit may or may not have taken effect, possibly after a status change). The action's
/// exception is the <see cref="Exception.InnerException"/>. The caller must request a status re-check and
/// treat the action's outcome as uncertain.
/// </summary>
public sealed class TenantFenceLockLostException : Exception
{
    public TenantFenceLockLostException()
    {
    }

    public TenantFenceLockLostException(string message)
        : base(message)
    {
    }

    public TenantFenceLockLostException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public TenantFenceLockLostException(TenantStatusSnapshot status, string reason, Exception innerException)
        : base($"The tenant status lock for {status?.TenantId} was lost ({reason}) while the fenced action failed.", innerException)
    {
        Status = status;
        Reason = reason;
    }

    public TenantStatusSnapshot? Status { get; }

    public string? Reason { get; }
}

/// <summary>Tenancy & Org public API (doc 05 §3).</summary>
public interface ITenancyApi
{
    /// <summary>The tenant's state, or null if it doesn't exist (read outside the request unit of work).</summary>
    Task<TenantState?> GetTenantStateAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fresh status read from PostgreSQL (never a cache), outside the request unit of work; null if the
    /// tenant doesn't exist. Database errors are thrown: callers fail closed (e.g. publish request → 503).
    /// </summary>
    Task<TenantStatusSnapshot?> GetTenantStatusAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tenant-status fence for the publish commit (D5-7): opens a short transaction, reads the tenant row
    /// <c>FOR SHARE</c> (lock timeout ≈ 2 s) and, only if the tenant is active, runs <paramref name="action"/>
    /// while holding the lock, so a concurrent status change waits and lands after it. Keep the action to the
    /// DynamoDB commit call — never builds, snapshot generation or S3 uploads.
    /// <para>The lock is held at most the configured hold time (server-side idle-in-transaction timeout). After
    /// the action, the fence checks on the same session that the lock was held throughout; if not, it returns
    /// <see cref="TenantFenceOutcome.CompletedLockLost"/>, or throws <see cref="TenantFenceLockLostException"/>
    /// when the action also threw. Otherwise the action's exceptions propagate unchanged.</para>
    /// </summary>
    Task<TenantFenceResult<T>> RunWhileTenantActiveAsync<T>(
        Guid tenantId, Func<TenantStatusSnapshot, CancellationToken, Task<T>> action, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a <see cref="TenancyEvents.TenantStatusChanged"/> event with the current status and version and
    /// <paramref name="reason"/>, so status consumers re-evaluate the tenant (e.g. after
    /// <see cref="TenantFenceOutcome.CompletedLockLost"/>). Committed on return; database errors are thrown.
    /// Returns the event's message ID, or null if the tenant doesn't exist.
    /// </summary>
    Task<Guid?> RequestTenantStatusRecheckAsync(Guid tenantId, string reason, CancellationToken cancellationToken = default);

    /// <summary>The business's name as its staff and guests see it, or null if it doesn't exist; outside the request unit of work.</summary>
    Task<string?> GetBusinessNameAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>Within the current unit of work: true if every location belongs to the selected tenant.</summary>
    Task<bool> LocationsBelongToTenantAsync(IReadOnlyCollection<Guid> locationIds, CancellationToken cancellationToken = default);

    /// <summary>Within the current unit of work: the selected tenant's profile, or null if there is none.</summary>
    Task<TenantProfile?> GetCurrentTenantProfileAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Every location of <paramref name="tenantId"/> (active or not), read fresh under that tenant's row-level
    /// security, whatever the tenant's status. Used by the suspension takedown (D5-13) to mark manifests.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListTenantLocationIdsAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fresh state for a location's public manifest (slice 5d), outside the request unit of work and whatever the
    /// tenant's status; null if the tenant doesn't exist. Database errors are thrown.
    /// </summary>
    Task<PublicLocationState?> GetPublicLocationStateAsync(Guid tenantId, Guid locationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The public route of a location (slice 6e, D6-20): the business's and the location's slugs, read fresh under the
    /// tenant's row-level security whatever its status; null if either doesn't exist. QR and route files carry them.
    /// </summary>
    Task<LocationRoute?> GetLocationRouteAsync(Guid tenantId, Guid locationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="GetPublicLocationStateAsync"/> for every location of the tenant, in one statement (the
    /// reconciler's input check, D6-14); empty if the tenant doesn't exist or has no locations.
    /// </summary>
    Task<IReadOnlyList<PublicLocationEntry>> ListPublicLocationStatesAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Worker only (platform role; throws where it isn't configured): every tenant with its status, version and
    /// previous status, for the scheduled reconciler (D6-15) — except tenants being or already deleted, whose data
    /// the purge removes.
    /// </summary>
    Task<IReadOnlyList<TenantStatusSnapshot>> ListTenantsForReconcilerAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Worker only (platform role; throws where it isn't configured): tenants the takedown reconciler must
    /// check (D5-13 step 5) — every tenant that isn't active, plus those whose status changed at or after
    /// <paramref name="changedSince"/> — except tenants being or already deleted, whose data the purge removes.
    /// </summary>
    Task<IReadOnlyList<TenantStatusSnapshot>> ListTenantsForTakedownAsync(DateTimeOffset changedSince, CancellationToken cancellationToken = default);
}

public enum TenantOperation
{
    Read,
    Write,
}

public sealed record TenantAccessDecision(bool Allowed, string? Reason)
{
    public static TenantAccessDecision Allow { get; } = new(true, null);
}

/// <summary>
/// Billing seam: decides whether a tenant may perform an operation given its commercial state
/// ("restaurant usage requires an active subscription or an eligible free trial", product owner,
/// 2026-11-23). The rules are NOT defined yet (billing phase); the default implementation allows
/// everything and only exists so the rules can be added in one place later.
/// </summary>
public interface ITenantAccessPolicy
{
    TenantAccessDecision Evaluate(TenantState state, TenantOperation operation);
}
