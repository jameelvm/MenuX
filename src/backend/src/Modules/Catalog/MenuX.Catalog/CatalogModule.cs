using MenuX.Catalog.Application;
using MenuX.Catalog.Contracts;
using MenuX.Catalog.Infrastructure;
using MenuX.Infrastructure.Dynamo;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Catalog;

/// <summary>Registers the Catalog module. Needs AddMenuXDynamo in the host.</summary>
public static class CatalogModule
{
    /// <summary>Module key of the catalog purge in <c>tenant_deletion_module_status</c>.</summary>
    public const string PurgeModuleKey = "catalog";

    public static IServiceCollection AddCatalogModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTable(CatalogTable.Definition);
        services.AddScoped<CatalogStore>();
        services.AddScoped<CatalogProfileProvider>();
        services.AddScoped<CatalogItemService>();
        services.AddScoped<ModifierGroupService>();
        services.AddScoped<ICatalogApi, CatalogApi>();
        return services;
    }

    /// <summary>Worker-only: the catalog tenant purge through TenantIndex (doc 07 §7.3; ADR-09).</summary>
    public static IServiceCollection AddCatalogWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTenantPurge(PurgeModuleKey, CatalogTable.Name);
        services.AddDynamoTenantExport(PurgeModuleKey, CatalogTable.Name, new DynamoExportMap(
            new Dictionary<string, string> { ["ITEM"] = "items", ["MODGRP"] = "modifierGroups" }, ["OUTBOX"]));
        return services;
    }
}
