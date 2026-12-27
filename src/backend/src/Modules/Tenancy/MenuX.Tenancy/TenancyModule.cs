using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Export;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Reconciliation;
using MenuX.Infrastructure.Storage;
using MenuX.Tenancy.Contracts;
using MenuX.Tenancy.Deletion;
using MenuX.Tenancy.Export;
using MenuX.Tenancy.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Tenancy;

/// <summary>Registers the Tenancy module. Needs AddMenuXPersistence and AddMenuXS3 (exports) in the host.</summary>
public static class TenancyModule
{
    public static IServiceCollection AddTenancyModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddTenantScopedDbContext<TenancyDbContext>((options, tenant) => new TenancyDbContext(options, tenant));
        services.AddOptions<TenantFenceOptions>(); // defaults; the worker (which runs the fenced commit) binds its section
        services.AddScoped<ITenancyApi, TenancyApi>();
        services.AddS3Bucket(TenantExportFiles.Bucket);
        services.AddOptions<TenantExportOptions>().BindConfiguration(TenantExportOptions.Section);
        services.AddSingleton<ITenantAccessPolicy, BillingRulesPendingAccessPolicy>();
        return services;
    }

    /// <summary>
    /// Worker-only services (needs AddMenuXPlatformPersistence and AddMenuXSqs): the tenancy outbox, the
    /// tenant status reader for the consumer's tenant gate, the tenancy purge, the purge-task handler and
    /// the deletion supervisor (optionally as a hosted service).
    /// </summary>
    public static IServiceCollection AddTenancyWorker(this IServiceCollection services, IConfiguration configuration, bool runSupervisor = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.Configure<TenantDeletionOptions>(configuration.GetSection(TenantDeletionOptions.Section));
        services.Configure<TenantFenceOptions>(configuration.GetSection(TenantFenceOptions.Section));
        services.AddMenuXOutbox(TenancyOutbox.Schema);
        services.AddScoped<ITenantStatusReader, TenantStatusReader>();
        services.AddSingleton<ITenantDataPurge, TenancyTenantPurge>();
        services.AddMessageHandler<PurgeModuleHandler>(
            QueueNames.Tenancy, TenantDeletionSupervisor.PurgeModuleMessageType, TenantRequirement.AnyStatus);
        services.AddSingleton<ITenantDataExport, TenancyTenantExport>();
        services.AddMessageHandler<TenantExportHandler>(QueueNames.Tenancy, TenantExportFiles.MessageType, TenantRequirement.AnyStatus);
        services.AddReconcilerSweep<TenantExportSweep>();
        services.AddSingleton<TenantDeletionSupervisor>();
        if (runSupervisor)
        {
            services.AddHostedService<TenantDeletionSupervisorService>();
        }

        return services;
    }
}
