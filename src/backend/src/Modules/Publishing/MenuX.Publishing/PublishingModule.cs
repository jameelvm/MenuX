using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Publishing.Application;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;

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
        services.AddScoped<TenantGuardStore>();
        return services;
    }

    /// <summary>
    /// Worker-only: the publishing tenant purge (TenantIndex; <c>TENANTGUARD</c> deleted last, doc 07 §3.3)
    /// and the tenant status projection (D5-7), which runs for every tenant status.
    /// </summary>
    public static IServiceCollection AddPublishingWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTenantPurge(PurgeModuleKey, PublishingTable.Name, TenantGuardStore.KeyFor);
        services.AddMessageHandler<TenantStatusChangedHandler>(
            QueueNames.Events, TenancyEvents.TenantStatusChanged, TenantRequirement.AnyStatus);
        return services;
    }
}
