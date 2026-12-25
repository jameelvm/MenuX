namespace MenuX.Infrastructure.Deletion;

/// <summary>
/// One module's tenant purge (doc 07 §7.3 step 4, doc 08 §4.1). Every module that stores tenant data
/// registers one; the Tenancy deletion supervisor creates a <c>tenant_deletion_module_status</c> row per
/// registered module and enqueues one <c>tenancy</c> task for each.
/// Rules:
/// <list type="bullet">
/// <item>Runs as the platform role, only for a tenant in status <c>deleting</c>.</item>
/// <item>Idempotent and resumable: called repeatedly until a pass deletes nothing.</item>
/// <item>Writes no outbox records, so purging triggers nothing downstream (TI-5).</item>
/// </list>
/// </summary>
public interface ITenantDataPurge
{
    /// <summary>Module key stored in <c>tenant_deletion_module_status.module</c>, e.g. <c>identity</c>.</summary>
    string ModuleKey { get; }

    /// <summary>
    /// True for the module whose files guests can open (Publishing): the other modules start only after its first
    /// erase is finished, so no guest opens a menu while the rest is being erased (doc 07 §7.3 step 4.1).
    /// </summary>
    bool RunsFirst => false;

    /// <summary>Deletes (a batch of) the tenant's data in this module; returns the number of rows/items deleted.</summary>
    Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken);
}
