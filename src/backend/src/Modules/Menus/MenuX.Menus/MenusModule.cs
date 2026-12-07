using MenuX.Infrastructure.Dynamo;
using MenuX.Menus.Application;
using MenuX.Menus.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Menus;

/// <summary>Registers the Menu Authoring module. Needs AddMenuXDynamo in the host.</summary>
public static class MenusModule
{
    /// <summary>Module key of the menus purge in <c>tenant_deletion_module_status</c>.</summary>
    public const string PurgeModuleKey = "menus";

    public static IServiceCollection AddMenusModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTable(MenusTable.Definition);
        services.AddScoped<MenuStore>();
        services.AddScoped<MenuProfileProvider>();
        services.AddScoped<MenuService>();
        return services;
    }

    /// <summary>Worker-only: the menus tenant purge through TenantIndex (doc 07 §7.3; ADR-09).</summary>
    public static IServiceCollection AddMenusWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTenantPurge(PurgeModuleKey, MenusTable.Name);
        return services;
    }
}
