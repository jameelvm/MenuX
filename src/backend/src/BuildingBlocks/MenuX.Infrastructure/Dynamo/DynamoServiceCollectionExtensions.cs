using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MenuX.Infrastructure.Dynamo;

public static class DynamoServiceCollectionExtensions
{
    /// <summary>
    /// DynamoDB client (DynamoDB Local until the final AWS phase), the table registry and the scoped
    /// <see cref="DynamoItemWriter"/>. With <paramref name="provisionOnStart"/>, the registered tables are
    /// created locally on start when <c>Dynamo:ProvisionTables</c> is set.
    /// </summary>
    public static IServiceCollection AddMenuXDynamo(this IServiceCollection services, IConfiguration configuration, bool provisionOnStart = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.Configure<DynamoOptions>(configuration.GetSection(DynamoOptions.Section));
        services.AddSingleton(sp => DynamoClientFactory.Create(sp.GetRequiredService<IOptions<DynamoOptions>>().Value));
        Registry(services);
        services.AddScoped<DynamoItemWriter>();
        if (provisionOnStart)
        {
            services.AddHostedService<DynamoTableProvisioningService>();
        }

        return services;
    }

    /// <summary>Registers a module table (called by the owning module).</summary>
    public static IServiceCollection AddDynamoTable(this IServiceCollection services, DynamoTableDefinition table)
    {
        Registry(services).Add(table);
        return services;
    }

    /// <summary>
    /// Registers the tenant purge for a module table (worker): deletes the tenant's items found through
    /// TenantIndex. <paramref name="moduleKey"/> is the row key in <c>tenant_deletion_module_status</c>.
    /// </summary>
    public static IServiceCollection AddDynamoTenantPurge(this IServiceCollection services, string moduleKey, string table)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        services.AddSingleton<Deletion.ITenantDataPurge>(sp => new DynamoTenantPurge(moduleKey, table, sp.GetRequiredService<IServiceScopeFactory>()));
        return services;
    }

    /// <summary>Registers the module table's part of a business's export (worker): <c>{moduleKey}.json</c> (D8-2).</summary>
    public static IServiceCollection AddDynamoTenantExport(this IServiceCollection services, string moduleKey, string table, DynamoExportMap map)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<Export.ITenantDataExport>(sp => new DynamoTenantExport(moduleKey, table, map, sp.GetRequiredService<IServiceScopeFactory>()));
        return services;
    }

    /// <summary>
    /// The DynamoDB outbox relay (worker; needs AddMenuXSqs): sends <c>OUTBOX</c> items of tables registered
    /// with <c>HasOutbox</c> to SQS, continuously when <paramref name="runInBackground"/> is set.
    /// </summary>
    public static IServiceCollection AddDynamoOutboxRelay(this IServiceCollection services, bool runInBackground = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<DynamoOutboxRelay>();
        if (runInBackground)
        {
            services.AddHostedService<DynamoOutboxRelayService>();
        }

        return services;
    }

    private static DynamoTableRegistry Registry(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.FirstOrDefault(d => d.ServiceType == typeof(DynamoTableRegistry))?.ImplementationInstance is DynamoTableRegistry existing)
        {
            return existing;
        }

        var registry = new DynamoTableRegistry();
        services.AddSingleton(registry);
        return registry;
    }
}
