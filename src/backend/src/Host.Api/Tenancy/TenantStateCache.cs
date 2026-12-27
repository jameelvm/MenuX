using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Caching.Memory;

namespace MenuX.Host.Api.Tenancy;

/// <summary>Removes entries of the <see cref="TenantResolutionMiddleware"/> cache when a business's status changes.</summary>
internal sealed class TenantStateCache(IMemoryCache cache) : ITenantStateCache
{
    internal static object Key(Guid tenantId) => ("tenant-state", tenantId);

    public void Forget(Guid tenantId) => cache.Remove(Key(tenantId));
}
