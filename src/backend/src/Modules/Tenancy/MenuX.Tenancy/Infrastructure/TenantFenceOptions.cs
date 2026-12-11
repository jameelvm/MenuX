namespace MenuX.Tenancy.Infrastructure;

/// <summary>
/// Limits of the tenant-status fence (<c>RunWhileTenantActiveAsync</c>, D5-7), section <c>TenantFence</c>.
/// <para>
/// The fenced action is a single DynamoDB <c>TransactWriteItems</c> call (the publish commit, ≤ 100 items).
/// Expected duration: tens of milliseconds, p99 well under a second. Its worst case is bounded by the commit
/// call's own budget, which slice 5c must configure at ≤ 10 s (≈ 3 attempts × 3 s timeout + backoff).
/// The hold limit sits above that budget, so a slow but healthy commit is never cut, and below the point where
/// a blocked suspension becomes an operational problem: a suspension waits at most
/// <see cref="MaxHoldTime"/> for a fence it collides with.
/// </para>
/// </summary>
public sealed class TenantFenceOptions
{
    public const string Section = "TenantFence";

    /// <summary>Wait for the tenant row lock (<c>lock_timeout</c>; D5-7: ≈ 2 s). Exceeded → Unverified.</summary>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Longest time the session may hold the lock while the action runs (server-side
    /// <c>idle_in_transaction_session_timeout</c>): the server ends the session, releasing the lock, and the
    /// fence reports <c>CompletedLockLost</c>. 15 s = the 10 s commit budget + 5 s margin.
    /// </summary>
    public TimeSpan MaxHoldTime { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Server-side TCP keepalive for the fence session (<c>tcp_keepalives_idle/interval/count</c>): if the
    /// worker's host disappears without closing the connection, the server notices after
    /// idle + interval × count = 5 + 2 × 3 = 11 s, before <see cref="MaxHoldTime"/>, and releases the lock.
    /// </summary>
    public int KeepaliveIdleSeconds { get; set; } = 5;

    public int KeepaliveIntervalSeconds { get; set; } = 2;

    public int KeepaliveCount { get; set; } = 3;

    /// <summary>
    /// Client-side limit for the post-action lock check: if the server is unreachable, the fence reports
    /// <c>CompletedLockLost</c> after this time instead of waiting for the OS TCP timeout.
    /// </summary>
    public TimeSpan VerifyTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
