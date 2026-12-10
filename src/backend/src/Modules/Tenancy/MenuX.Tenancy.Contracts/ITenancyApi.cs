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
/// status change, from any code path (database trigger).
/// </summary>
public sealed record TenantStatusSnapshot(Guid TenantId, string Status, long StatusVersion)
{
    public bool IsActive => Status == TenantStatuses.Active;
}

/// <summary>Events written by the Tenancy module (queue <c>events</c>).</summary>
public static class TenancyEvents
{
    /// <summary>Written by a database trigger in the same transaction as every status change (D5-7).</summary>
    public const string TenantStatusChanged = "tenancy.tenant_status_changed";
}

public sealed record TenantStatusChangedEvent(Guid TenantId, string Status, long StatusVersion);

public enum TenantFenceOutcome
{
    /// <summary>The tenant was active and the action ran while its status row was locked.</summary>
    Completed,

    /// <summary>The tenant doesn't exist or isn't active; the action didn't run.</summary>
    NotActive,

    /// <summary>The status couldn't be read or locked (database error, lock timeout); the action didn't run. Fail closed.</summary>
    Unverified,
}

/// <summary>Result of <see cref="ITenancyApi.RunWhileTenantActiveAsync{T}"/>; <see cref="Value"/> only when completed.</summary>
public sealed record TenantFenceResult<T>(TenantFenceOutcome Outcome, TenantStatusSnapshot? Status, T? Value, string? Reason);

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
    /// DynamoDB commit call — never builds, snapshot generation or S3 uploads. Exceptions from the action
    /// propagate.
    /// </summary>
    Task<TenantFenceResult<T>> RunWhileTenantActiveAsync<T>(
        Guid tenantId, Func<TenantStatusSnapshot, CancellationToken, Task<T>> action, CancellationToken cancellationToken = default);

    /// <summary>Within the current unit of work: true if every location belongs to the selected tenant.</summary>
    Task<bool> LocationsBelongToTenantAsync(IReadOnlyCollection<Guid> locationIds, CancellationToken cancellationToken = default);

    /// <summary>Within the current unit of work: the selected tenant's profile, or null if there is none.</summary>
    Task<TenantProfile?> GetCurrentTenantProfileAsync(CancellationToken cancellationToken = default);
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
