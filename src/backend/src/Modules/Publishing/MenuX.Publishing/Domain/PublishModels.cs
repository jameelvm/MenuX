namespace MenuX.Publishing.Domain;

/// <summary>Job types (doc 04 §4.1). Slice 5c requests PUBLISH only; ROLLBACK and UNPUBLISH come in week 6.</summary>
public static class JobTypes
{
    public const string Publish = "PUBLISH";
    public const string Rollback = "ROLLBACK";
    public const string Unpublish = "UNPUBLISH";
}

/// <summary>Job statuses (doc 04 §4.1). COMMITTED waits for the manifests of every affected location, then LIVE.</summary>
public static class JobStatuses
{
    public const string Requested = "REQUESTED";
    public const string Building = "BUILDING";
    public const string Committed = "COMMITTED";
    public const string Live = "LIVE";
    public const string Unchanged = "UNCHANGED";
    public const string Superseded = "SUPERSEDED";
    public const string Failed = "FAILED";

    /// <summary>
    /// No worker acts on the job again. COMMITTED is not terminal for the job's lifecycle (it waits for
    /// LIVE), but the build worker treats it as done: a redelivered message is acknowledged and ignored.
    /// </summary>
    public static bool IsDoneForWorker(string status) => status is Committed or Live or Unchanged or Superseded or Failed;
}

/// <summary><c>CURRENT.status</c>: LIVE, or UNPUBLISHED (week 6).</summary>
public static class PointerStatuses
{
    public const string Live = "LIVE";
    public const string Unpublished = "UNPUBLISHED";
}

/// <summary>A publish job (<c>JOB#{id}</c>, doc 07 §3.3).</summary>
/// <param name="AwaitVersions">
/// Per affected location, the <c>MANIFEST.dirtyVersion</c> this job's own marking produced; null until every location
/// was marked. The job is LIVE once each location's <c>builtVersion</c> has reached it (D5-9, D5-19).
/// </param>
public sealed record PublishJob(
    Guid Id,
    Guid MenuId,
    string Type,
    string Status,
    long? DraftVersion,
    long? SourceChangeSeq,
    long? ExpectedRevision,
    string? LeaseToken,
    DateTimeOffset? LeaseUntil,
    int Attempt,
    IReadOnlyList<PublishError> Errors,
    long? PublishNumber,
    IReadOnlyList<Guid> AffectedLocations,
    IReadOnlyDictionary<Guid, long>? AwaitVersions,
    Guid RequestedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The authoritative publication pointer (<c>CURRENT</c>; ADR-10).</summary>
/// <param name="Schedule">Canonical JSON of the published schedule (null = always available), compared as a string.</param>
public sealed record PublicationPointer(
    Guid MenuId,
    string Status,
    long PublishNumber,
    long PointerRevision,
    string SnapshotKey,
    string Checksum,
    long SourceDraftVersion,
    long SourceChangeSeq,
    long LiveDraftVersion,
    IReadOnlyList<Guid> LocationIds,
    string? Schedule,
    DateTimeOffset PublishedAt,
    Guid PublishedBy,
    Guid JobId);

/// <summary>An immutable published version (<c>VER#n</c>).</summary>
public sealed record PublishedVersion(
    long PublishNumber,
    string SnapshotKey,
    string Checksum,
    long SourceDraftVersion,
    long SourceChangeSeq,
    IReadOnlyList<Guid> LocationIds,
    string? Schedule,
    int ItemCount,
    DateTimeOffset PublishedAt,
    Guid PublishedBy,
    Guid JobId);

/// <summary>The per-menu lock (<c>ACTIVEJOB</c>); exists only while a job is non-terminal.</summary>
public sealed record ActiveJobLock(Guid JobId, string Type, long? DraftVersion);

/// <summary>A stored <c>Idempotency-Key</c> (D5-11; joined keys D5-18).</summary>
public sealed record IdempotencyRecord(Guid JobId, Guid UserId, long DraftVersion, string RequestHash, DateTimeOffset ExpiresAt);
