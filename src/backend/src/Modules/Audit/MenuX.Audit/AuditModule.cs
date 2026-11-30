using MenuX.Audit.Contracts;
using MenuX.Audit.Infrastructure;
using MenuX.Infrastructure.Deletion;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Audit;

/// <summary>Registers the Audit module. Needs AddMenuXPersistence in the host.</summary>
public static class AuditModule
{
    public static IServiceCollection AddAuditModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IAuditLog, AuditLog>();
        return services;
    }

    /// <summary>Worker-only services: the audit tenant purge (needs AddMenuXPlatformPersistence).</summary>
    public static IServiceCollection AddAuditWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<ITenantDataPurge, AuditTenantPurge>();
        return services;
    }
}
