using MenuX.Infrastructure.Web;
using MenuX.Audit;
using MenuX.Catalog;
using MenuX.Identity;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Reconciliation;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Telemetry;
using MenuX.Media;
using MenuX.Menus;
using MenuX.Notifications;
using MenuX.Publishing;
using MenuX.Tenancy;

namespace MenuX.Host.Worker;

/// <summary>
/// The worker's composition (ADR-18): application-role persistence for tenant-scoped handlers,
/// platform-role persistence for the relay, purges and supervisor, SQS (emulator only until the final
/// AWS phase), and the modules. Public so integration tests build the same container.
/// </summary>
public static class WorkerComposition
{
    public static IServiceCollection AddMenuXWorker(this IServiceCollection services, IConfiguration configuration, bool runBackgroundServices = true)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddMenuXTelemetry(configuration, "menux-worker");
        services.AddMenuXPersistence(_ => configuration.GetConnectionString("App")
            ?? throw new InvalidOperationException("ConnectionStrings:App is not configured."));
        services.AddMenuXPlatformPersistence(_ => configuration.GetConnectionString("Platform")
            ?? throw new InvalidOperationException("ConnectionStrings:Platform is not configured."));
        services.AddMenuXSqs(configuration, runBackgroundServices);
        services.AddMenuXDynamo(configuration, provisionOnStart: runBackgroundServices);
        services.AddDynamoOutboxRelay(runBackgroundServices);
        services.AddMenuXReconciler(configuration, runBackgroundServices); // the modules add their sweeps (D6-15)
        services.AddRateLimitCleanup(); // expired admin API counters (D6-21)
        services.AddMenuXS3(configuration, provisionOnStart: runBackgroundServices);

        services
            .AddTenancyModule()
            .AddIdentityModule()
            .AddCatalogModule()
            .AddMenusModule()
            .AddPublishingModule()
            .AddMediaModule()
            .AddNotificationsModule()
            .AddAuditModule();

        // Worker-only parts: tenant purges per module, purge-task handler, deletion supervisor.
        services
            .AddTenancyWorker(configuration, runBackgroundServices)
            .AddIdentityWorker(configuration)
            .AddCatalogWorker()
            .AddMenusWorker()
            .AddPublishingWorker()
            .AddMediaWorker()
            .AddNotificationsWorker(configuration)
            .AddAuditWorker();
        return services;
    }
}
