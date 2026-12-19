namespace MenuX.Publishing.Contracts;

/// <summary>
/// Publishing integration events (doc 04 §4.1; D5-2, D5-9, D5-10, D5-15). Publishing writes each one as a
/// DynamoDB <c>OUTBOX</c> item in the Publishing table, in the same transaction as the outcome it reports; the
/// relay sends it to the SQS <c>events</c> queue. The tenant is the message's tenant attribute, never part of
/// the payload. Consumers must tolerate duplicates and any order.
/// </summary>
public static class PublishingEvents
{
    /// <summary>A PUBLISH, ROLLBACK or UNPUBLISH committed: <c>CURRENT</c> moved to a new <c>pointerRevision</c>.</summary>
    public const string MenuPublicationCommitted = "publishing.menu_publication_committed";

    /// <summary>A PUBLISH ended UNCHANGED (D5-10): its snapshot, locations and schedule equal <c>CURRENT</c>.</summary>
    public const string MenuPublishUnchanged = "publishing.menu_publish_unchanged";

    /// <summary>
    /// Every location affected by a committed job has a manifest at least as new as the commit (job → LIVE, slice 5d).
    /// Says nothing about the tenant: a suspended tenant's manifests are up to date and "unavailable" (D5-19).
    /// </summary>
    public const string MenuLive = "publishing.menu_live";
}

/// <summary>Publication types of a commit.</summary>
public static class PublicationTypes
{
    public const string Publish = "PUBLISH";
    public const string Rollback = "ROLLBACK";
    public const string Unpublish = "UNPUBLISH";
}

/// <summary>
/// Payload of <see cref="PublishingEvents.MenuPublicationCommitted"/>, written by the commit transaction.
/// </summary>
/// <param name="MenuId">The menu.</param>
/// <param name="JobId">The job that committed.</param>
/// <param name="PublicationType">One of <see cref="PublicationTypes"/>.</param>
/// <param name="PublishNumber">The <c>CURRENT.publishNumber</c> this commit set.</param>
/// <param name="PointerRevision">The new <c>CURRENT.pointerRevision</c> (<c>expectedRevision + 1</c>), the publication order (D5-15).</param>
/// <param name="SourceChangeSeq">
/// PUBLISH only (required there): the menu header's <c>changeSeq</c> captured by this build attempt before any
/// catalog read (D5-2); null for ROLLBACK and UNPUBLISH.
/// </param>
public sealed record MenuPublicationCommittedEvent(
    Guid MenuId, Guid JobId, string PublicationType, long PublishNumber, long PointerRevision, long? SourceChangeSeq);

/// <summary>Payload of <see cref="PublishingEvents.MenuLive"/>, written in the transaction that makes the job LIVE.</summary>
public sealed record MenuLiveEvent(Guid MenuId, Guid JobId, string PublicationType, long PublishNumber);

/// <summary>
/// Payload of <see cref="PublishingEvents.MenuPublishUnchanged"/>, written by the UNCHANGED transaction (job →
/// UNCHANGED, <c>ACTIVEJOB</c> deleted, <c>ConditionCheck</c> on <c>CURRENT.pointerRevision</c>).
/// </summary>
/// <param name="MenuId">The menu.</param>
/// <param name="JobId">The PUBLISH job that ended UNCHANGED.</param>
/// <param name="LivePublishNumber">The <c>CURRENT.publishNumber</c> that already matches (diagnostics).</param>
/// <param name="PointerRevision">The <c>CURRENT.pointerRevision</c> the <c>ConditionCheck</c> verified (D5-15).</param>
/// <param name="SourceChangeSeq">The header's <c>changeSeq</c> captured by this build attempt (D5-2).</param>
public sealed record MenuPublishUnchangedEvent(Guid MenuId, Guid JobId, long LivePublishNumber, long PointerRevision, long SourceChangeSeq);
