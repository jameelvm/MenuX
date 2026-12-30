namespace MenuX.Publishing.Domain;

/// <summary>Job types (doc 04 §4.1): publish the draft, go back to an earlier version, take the menu offline.</summary>
public static class JobTypes
{
    public const string Publish = "PUBLISH";
    public const string Rollback = "ROLLBACK";
    public const string Unpublish = "UNPUBLISH";

    /// <summary>Only a lock while the cleanup deletes files of old versions (D8-10): it has no job item.</summary>
    public const string Cleanup = "CLEANUP";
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

/// <summary><c>CURRENT.status</c>: LIVE, or UNPUBLISHED after an UNPUBLISH commit.</summary>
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
/// <param name="DraftVersion">PUBLISH only: the draft version being published.</param>
/// <param name="ExpectedRevision">
/// PUBLISH: <c>CURRENT.pointerRevision</c> at the claim. ROLLBACK and UNPUBLISH: the revision the member saw, set by
/// the request and never changed; the job commits only on top of exactly that revision (D6-1).
/// </param>
/// <param name="TargetPublishNumber">ROLLBACK only: the version to restore.</param>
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
    DateTimeOffset UpdatedAt,
    long? TargetPublishNumber = null);

/// <summary>The authoritative publication pointer (<c>CURRENT</c>; ADR-10).</summary>
/// <param name="Schedule">Canonical JSON of the published schedule (null = always available), compared as a string.</param>
/// <param name="RolledBackTo">The version a ROLLBACK restored; null after a PUBLISH or UNPUBLISH.</param>
/// <param name="Name">The published menu name by language (D7-14); null for a commit before slice 7a: the snapshot has it.</param>
/// <remarks>
/// While UNPUBLISHED, the snapshot fields still describe the last live content; <c>PublishedAt</c> and
/// <c>PublishedBy</c> are the unpublish.
/// </remarks>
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
    Guid JobId,
    long? RolledBackTo = null,
    IReadOnlyDictionary<string, string>? Name = null);

/// <summary>An immutable published version (<c>VER#n</c>). A rollback adds a new one; it never changes an old one.</summary>
/// <param name="RolledBackTo">The version this one restored, if a ROLLBACK created it.</param>
/// <param name="PurgedAt">Cleaned up (D5-5): it can't be restored any more. Its item stays.</param>
/// <param name="SnapshotRemoved">Its file was removed too, after the grace period.</param>
/// <param name="HasPriceConflict">D7-8, <see cref="StoredSnapshot.HasPriceConflict"/>; null for a version from before slice 7a.</param>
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
    Guid JobId,
    long? RolledBackTo = null,
    bool? HasPriceConflict = null,
    DateTimeOffset? PurgedAt = null,
    bool SnapshotRemoved = false);

/// <summary>The per-menu lock (<c>ACTIVEJOB</c>); exists only while a job is non-terminal.</summary>
public sealed record ActiveJobLock(Guid JobId, string Type, long? DraftVersion, long? TargetPublishNumber = null);

/// <summary>A stored <c>Idempotency-Key</c> (D5-11; joined keys D5-18).</summary>
public sealed record IdempotencyRecord(Guid JobId, Guid UserId, long? DraftVersion, string RequestHash, DateTimeOffset ExpiresAt);
