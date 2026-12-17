using MenuX.Infrastructure.Dynamo;
using MenuX.Publishing.Application;
using MenuX.Publishing.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MenuX.Publishing;

/// <summary>Registers the Publishing module (ADR-10). Needs AddMenuXDynamo in the host.</summary>
public static class PublishingModule
{
    /// <summary>Module key of the publishing purge in <c>tenant_deletion_module_status</c>.</summary>
    public const string PurgeModuleKey = "publishing";

    public static IServiceCollection AddPublishingModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTable(PublishingTable.Definition);
        services.AddScoped<TenantFencedCommit>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<PublishingStore>();
        services.AddScoped<PublishRequestService>();
        return services;
    }

    /// <summary>
    /// Worker-only: the publishing tenant purge (TenantIndex). The suspension takedown handler for
    /// <c>tenancy.tenant_status_changed</c> is added with slice 5c (D5-13).
    /// </summary>
    public static IServiceCollection AddPublishingWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTenantPurge(PurgeModuleKey, PublishingTable.Name);
        return services;
    }
}
