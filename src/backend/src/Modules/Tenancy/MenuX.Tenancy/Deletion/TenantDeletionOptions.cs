namespace MenuX.Tenancy.Deletion;

/// <summary>Tenant deletion timings (section <c>TenantDeletion</c>; doc 07 §7.3).</summary>
public sealed class TenantDeletionOptions
{
    public const string Section = "TenantDeletion";

    /// <summary>Grace period after the owner's request. 30 days is PROVISIONAL, pending legal review (L1, U13).</summary>
    public TimeSpan GracePeriod { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Quiet period between "deleting" and the first purge: longer than any job lease plus the status cache TTL.</summary>
    public TimeSpan QuietPeriod { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Supervisor interval (TI-10: every 15 minutes).</summary>
    public TimeSpan SupervisorInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Lease on a claimed module row; an expired lease can be reclaimed (crash recovery).</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Safety net (ADR-18 §7): a pending module row whose task was enqueued this long ago without progress is
    /// enqueued again. Duplicates are harmless (the claim is conditional).
    /// </summary>
    public TimeSpan RequeueAfter { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Delay before a failed module purge is enqueued again by the supervisor.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Upper bound on purge passes per task (each pass deletes a batch; the loop ends on an empty pass).</summary>
    public int MaxPurgePasses { get; set; } = 1000;
}
