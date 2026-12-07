namespace MenuX.Catalog.Contracts;

/// <summary>
/// Catalog integration events (F3, approved 2026-12-06; doc 13 §1f D3-6). Catalog writes each one as a
/// DynamoDB <c>OUTBOX</c> item in the same transaction as the item or group write; the relay sends it to
/// the SQS <c>events</c> queue. The tenant is the message's tenant attribute, never part of the payload.
/// Consumers must tolerate duplicates and any order: <c>Version</c> is the item's or group's version after
/// the write, for diagnostics; consumers act on current state, not on the payload.
/// </summary>
public static class CatalogEvents
{
    /// <summary>An item was created or its content changed (including its image reference).</summary>
    public const string ItemChanged = "catalog.item_changed";

    /// <summary>An item was archived or restored.</summary>
    public const string ItemArchived = "catalog.item_archived";

    /// <summary>A modifier group was created, changed, archived or restored.</summary>
    public const string ModifierGroupChanged = "catalog.modifier_group_changed";
}

public sealed record ItemChangedEvent(Guid ItemId, long Version);

public sealed record ItemArchivedEvent(Guid ItemId, long Version, bool Archived);

public sealed record ModifierGroupChangedEvent(Guid GroupId, long Version);
