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
