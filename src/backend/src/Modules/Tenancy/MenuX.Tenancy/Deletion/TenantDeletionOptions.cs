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

    /// <summary>First check after a module is erased; anything a late writer left is erased and the check repeated.</summary>
    public TimeSpan FirstCheckDelay { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Second check, counted from the first clean one; only then is the module done.</summary>
    public TimeSpan SecondCheckDelay { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Delay before a failed module purge is tried again; doubles with every further failure in a row.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Upper bound of the growing retry delay.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromHours(6);

    /// <summary>Failures in a row from which each further failure raises the alarm (doc 07 §7.3: 3).</summary>
    public int AlarmAfterFailures { get; set; } = 3;

    /// <summary>Upper bound on purge passes per task (each pass deletes a batch; the loop ends on an empty pass).</summary>
    public int MaxPurgePasses { get; set; } = 1000;
}
