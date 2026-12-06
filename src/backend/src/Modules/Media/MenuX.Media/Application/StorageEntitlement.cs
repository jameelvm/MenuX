using MenuX.Infrastructure.Tenancy;
using MenuX.Media.Domain;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Options;

namespace MenuX.Media.Application;

/// <summary>The outcome of a storage check; <see cref="LimitBytes"/> is null when the plan is unlimited.</summary>
public sealed record StorageDecision(bool Allowed, long? LimitBytes);

/// <summary>
/// FR-MEDIA-04 seam: may the tenant store <c>additionalBytes</c> more? Upload workflows call only this, so
/// quota enforcement is switched on through plan configuration, never by changing upload logic.
/// </summary>
public interface IStorageEntitlement
{
    Task<StorageDecision> CheckAsync(StorageUsage usage, long additionalBytes, CancellationToken cancellationToken);
}

/// <summary>
/// Plan-based entitlement: the limit comes from <see cref="MediaOptions.StorageLimits"/> for the tenant's
/// <c>plan_key</c>. No entry = unlimited (the default for every plan until SaaS plans are decided, U7).
/// No billing, pricing or subscription logic here.
/// </summary>
internal sealed class PlanStorageEntitlement(ITenancyApi tenancy, ITenantContext tenant, IOptionsSnapshot<MediaOptions> options) : IStorageEntitlement
{
    public async Task<StorageDecision> CheckAsync(StorageUsage usage, long additionalBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(usage);
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("Storage checks need a tenant context.");
        var state = await tenancy.GetTenantStateAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (state is null || !options.Value.StorageLimits.TryGetValue(state.PlanKey, out var limit))
        {
            return new StorageDecision(true, null);
        }

        return new StorageDecision(usage.TotalBytes + additionalBytes <= limit, limit);
    }
}
