namespace MenuX.Audit.Contracts;

/// <summary>One thing a Super Admin did.</summary>
public sealed record SuperAdminEvent(DateTimeOffset OccurredAt, Guid ActorId, string Action, IReadOnlyDictionary<string, string?> Metadata);

/// <summary>
/// What Super Admins do (D8-7, D8-9), in the same transaction as the change. The metadata can hold an internal reason, so
/// these events belong to no tenant: a business never sees them, not in its audit log and not in its export. The database
/// refuses both calls unless the signed-in person is a Super Admin.
/// </summary>
public interface ISuperAdminAuditLog
{
    Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default);

    /// <summary>The events about one target, newest first.</summary>
    Task<IReadOnlyList<SuperAdminEvent>> ListAsync(string targetType, string targetId, int limit, CancellationToken cancellationToken = default);
}
