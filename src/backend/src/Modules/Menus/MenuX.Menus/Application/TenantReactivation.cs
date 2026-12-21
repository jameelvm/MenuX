using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Reconciliation;
using MenuX.Infrastructure.Tenancy;
using MenuX.Menus.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MenuX.Menus.Application;

/// <summary>
/// Reactivation marks every menu "unpublished changes" (D6-12, D6-13; product owner 2026-12-20): catalog change
/// events are dropped while a business isn't active, so a change made then never reached its menus.
/// <list type="bullet">
/// <item>Only for a real reactivation: the status read fresh from PostgreSQL is active and the previous status
/// <c>suspended</c> or <c>pending_deletion</c> (<see cref="TenantStatusSnapshot.IsReactivated"/>). Repeated active
/// updates write no event and don't move <c>status_version</c>; re-checks and duplicates find the record.</item>
/// <item>Recoverable: the <c>REACTIVATION</c> record (the newest <c>status_version</c> handled) is written only after
/// every menu is marked. A failure part-way leaves it older, so the SQS retry, and after the DLQ the reconciler,
/// run the whole marking again; marking twice is harmless.</item>
/// <item>Only the flag: <c>draftVersion</c>, <c>changeSeq</c> and <c>publicationRevision</c> stay as they are. A
/// publish whose build started before the suspension can't clear the flag afterwards: its commit checks the
/// status version (D6-13).</item>
/// </list>
/// </summary>
public static class TenantReactivation
{
    /// <summary>
    /// Marks every menu of <paramref name="tenantId"/> (the store's tenant) if its last status change was a
    /// reactivation not handled yet; returns the number of menus marked, or null if there was nothing to do.
    /// </summary>
    public static async Task<int?> MarkIfNeededAsync(MenuStore store, ITenancyApi tenancy, Guid tenantId, TimeProvider clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(tenancy);
        ArgumentNullException.ThrowIfNull(clock);

        // Read before the menus: a marking made after this read covers this reactivation (and any earlier one).
        if (await tenancy.GetTenantStatusAsync(tenantId, ct).ConfigureAwait(false) is not { IsReactivated: true } status
            || await store.GetReactivationHandledAsync(ct).ConfigureAwait(false) >= status.StatusVersion)
        {
            return null;
        }

        var marked = 0;
        foreach (var menu in await store.ListAsync(ct).ConfigureAwait(false))
        {
            if (await store.MarkReactivatedAsync(menu.Id, ct).ConfigureAwait(false))
            {
                marked++;
            }
        }

        await store.RecordReactivationHandledAsync(status.StatusVersion, clock.GetUtcNow(), ct).ConfigureAwait(false);
        return marked;
    }
}

/// <summary>
/// Menus' consumer of <c>tenancy.tenant_status_changed</c> (D6-12). Reads nothing from the payload but the tenant
/// (the consumer's tenant attribute): the status comes fresh from PostgreSQL. Failures are thrown, so SQS retries.
/// </summary>
public sealed partial class TenantReactivationHandler(
    MenuStore store, ITenancyApi tenancy, ITenantContext tenant, TimeProvider clock, ILogger<TenantReactivationHandler> logger) : IMessageHandler
{
    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("A tenant status event needs a tenant.");
        if (await TenantReactivation.MarkIfNeededAsync(store, tenancy, tenantId, clock, cancellationToken).ConfigureAwait(false) is int marked)
        {
            LogMarked(logger, message.MessageId, tenantId, marked);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{MessageId}: business {TenantId} reactivated, {Count} menu(s) marked with unpublished changes")]
    private static partial void LogMarked(ILogger logger, Guid messageId, Guid tenantId, int count);
}

/// <summary>
/// Reconciler sweep (D6-15): finishes a reactivation whose event was lost or whose marking ended in the DLQ — every
/// reactivated business whose <c>REACTIVATION</c> record is missing or older than its <c>status_version</c>.
/// </summary>
public sealed partial class ReactivationReconciler(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ReactivationReconciler> logger) : IReconcilerSweep
{
    public string Name => "menus.reactivation";

    public Task<int> RunOnceAsync(CancellationToken cancellationToken) => RunOnceAsync(null, cancellationToken);

    /// <summary>One sweep; <paramref name="includeTenant"/> limits it (tests sharing one database).</summary>
    public async Task<int> RunOnceAsync(Func<Guid, bool>? includeTenant, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<TenantStatusSnapshot> tenants;
        var listing = scopes.CreateAsyncScope();
        await using (listing.ConfigureAwait(false))
        {
            tenants = await listing.ServiceProvider.GetRequiredService<ITenancyApi>().ListTenantsForReconcilerAsync(cancellationToken).ConfigureAwait(false);
        }

        var repaired = 0;
        foreach (var candidate in tenants.Where(t => t.IsReactivated && includeTenant?.Invoke(t.TenantId) != false))
        {
            var scope = PlatformTenantScope.Create(scopes, candidate.TenantId); // a tenant ID from the registry, never a payload
            await using (scope.ConfigureAwait(false))
            {
                var services = scope.ServiceProvider;
                if (await TenantReactivation.MarkIfNeededAsync(
                    services.GetRequiredService<MenuStore>(), services.GetRequiredService<ITenancyApi>(), candidate.TenantId, clock, cancellationToken)
                    .ConfigureAwait(false) is int marked)
                {
                    repaired++;
                    LogRepaired(logger, candidate.TenantId, marked);
                }
            }
        }

        return repaired;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reconciler: reactivation of business {TenantId} wasn't handled; {Count} menu(s) marked now")]
    private static partial void LogRepaired(ILogger logger, Guid tenantId, int count);
}
