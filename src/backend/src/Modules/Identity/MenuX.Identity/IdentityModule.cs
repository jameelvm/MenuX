using MenuX.Identity.Application;
using MenuX.Identity.Contracts;
using MenuX.Identity.Infrastructure;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Export;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Identity;

/// <summary>Registers the Identity module. Needs AddMenuXPersistence (data source, unit of work) in the host.</summary>
public static class IdentityModule
{
    public static IServiceCollection AddIdentityModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<InvitationOptions>().BindConfiguration(InvitationOptions.Section);
        services.AddScoped<IIdentityApi, IdentityApi>();
        services.AddSingleton<InvitationAcceptance>();
        services.AddScoped<ISuperAdminCheck, SuperAdminCheck>();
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
        services.AddMenuXOutbox(IdentityMigrations.Schema);
        services.AddMessageHandler<SendInvitationHandler>(QueueNames.Notifications, SendInvitationHandler.MessageType);
        return services;
    }
}
