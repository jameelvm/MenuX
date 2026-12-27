using MenuX.Identity.Contracts;
using MenuX.Identity.Infrastructure;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Export;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Identity;

/// <summary>Registers the Identity module. Needs AddMenuXPersistence (data source, unit of work) in the host.</summary>
public static class IdentityModule
{
    public static IServiceCollection AddIdentityModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IIdentityApi, IdentityApi>();
        return services;
    }

    /// <summary>Worker-only services: the identity tenant purge, with access to delete login accounts (needs AddMenuXPlatformPersistence).</summary>
    public static IServiceCollection AddIdentityWorker(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.Configure<IdentityProviderOptions>(configuration.GetSection(IdentityProviderOptions.Section));
        services.AddHttpClient<IIdentityProviderAccounts, KeycloakAccounts>(http => http.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton<ITenantDataPurge, IdentityTenantPurge>();
        services.AddSingleton<ITenantDataExport, IdentityTenantExport>();
        return services;
    }
}
