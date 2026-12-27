using MenuX.Identity.Contracts;
using Microsoft.Extensions.Caching.Memory;

namespace MenuX.Host.Api.Tenancy;

/// <summary>Removes entries of the <see cref="TenantResolutionMiddleware"/> cache when someone's access changes.</summary>
internal sealed class MembershipCache(IMemoryCache cache) : IMembershipCache
{
    internal static object Key(Guid userId, Guid tenantId) => ("membership", userId, tenantId);

    public void Forget(Guid userId, Guid tenantId) => cache.Remove(Key(userId, tenantId));
}
