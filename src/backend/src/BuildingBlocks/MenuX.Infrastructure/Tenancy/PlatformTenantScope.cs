using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Infrastructure.Tenancy;

/// <summary>
/// A DI scope bound to one tenant, for platform background sweeps (e.g. the takedown reconciler, doc 04 §4.1 step 5)
/// that iterate the platform's own tenant list. Doc 09 §2: the tenant context is never taken from a request or
/// message payload; callers pass only tenant IDs read from the tenant registry (<c>ITenancyApi</c>), as the outbox
/// relay and the tenant purge do. Kept in Infrastructure so the architecture rule (only tenant resolution,
/// onboarding and Infrastructure set the tenant context) stays as it is.
/// </summary>
public static class PlatformTenantScope
{
    /// <summary>Creates a scope whose tenant context is <paramref name="tenantId"/> (no user).</summary>
    public static AsyncServiceScope Create(IServiceScopeFactory scopes, Guid tenantId)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenantId, null));
        return scope;
    }
}
