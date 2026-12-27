using MenuX.Catalog.Contracts;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Reconciliation;
using MenuX.Menus.Application;
using MenuX.Menus.Contracts;
using MenuX.Menus.Infrastructure;
using MenuX.Publishing.Contracts;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
        services.AddOptions<MenuReadOptions>().BindConfiguration(MenuReadOptions.Section);
        services.TryAddSingleton<IMenuPublishReadObserver, NoPublishReadObserver>(); // tests may register their own
        services.AddScoped<MenuStore>();
        services.AddScoped<MenuProfileProvider>();
        services.AddScoped<MenuService>();
        services.AddScoped<IMenuPublishSourceApi, MenuPublishSourceApi>();
        return services;
    }

    /// <summary>
    /// Worker-only: the menus tenant purge through TenantIndex (doc 07 §7.3; ADR-09), the catalog change event
    /// handler with its coverage check (F3, D5-2, D5-20), the publication event handler (D5-2, D5-10, D5-15) and
    /// the reactivation marking with its reconciler sweep (D6-12). No inbox: a duplicate catalog
    /// event only adds 1 to <c>changeSeq</c> again (the safe side), and the publication updates are conditional
    /// and idempotent.
    /// </summary>
    public static IServiceCollection AddMenusWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTenantPurge(PurgeModuleKey, MenusTable.Name);

        // LOCMENU repeats the locations of a menu; META and REACTIVATION are bookkeeping.
        services.AddDynamoTenantExport(PurgeModuleKey, MenusTable.Name, new DynamoExportMap(
            new Dictionary<string, string> { ["MENU"] = "menus", ["SEC"] = "sections", ["PLC"] = "placedItems" }, ["META", "LOCMENU", "REACTIVATION", "OUTBOX"])
        {
            HiddenAttributes = MenuStore.CounterAttributes,
            AddFromKey = DynamoExportMap.AddMenuId,
        });
        services.AddOptions<CatalogCoverageOptions>().BindConfiguration(CatalogCoverageOptions.Section);
        services.AddScoped<CatalogChangeHandler>();
        services.AddMessageHandler<CatalogEventsHandler>(QueueNames.Events, CatalogEvents.ItemChanged);
        services.AddMessageHandler<CatalogEventsHandler>(QueueNames.Events, CatalogEvents.ItemArchived);
        services.AddMessageHandler<CatalogEventsHandler>(QueueNames.Events, CatalogEvents.ModifierGroupChanged);
        services.AddMessageHandler<CatalogCoverageHandler>(QueueNames.Events, CatalogEventsHandler.MessageCoverageCheck, TenantRequirement.AnyStatus);
        services.AddMessageHandler<PublicationEventsHandler>(QueueNames.Events, PublishingEvents.MenuPublicationCommitted);
        services.AddMessageHandler<PublicationEventsHandler>(QueueNames.Events, PublishingEvents.MenuPublishUnchanged);

        // Reactivation (D6-12): the default tenant gate drops the event for a business that isn't active (nothing to
        // mark then); the handler re-reads the status anyway. The reconciler finishes a lost or failed marking.
        services.AddMessageHandler<TenantReactivationHandler>(QueueNames.Events, TenancyEvents.TenantStatusChanged);
        services.AddReconcilerSweep<ReactivationReconciler>();
        return services;
    }
}
