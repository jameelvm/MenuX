using MenuX.Catalog.Infrastructure;
using MenuX.Infrastructure.Dynamo;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Catalog;

/// <summary>Registers the Catalog module. Needs AddMenuXDynamo in the host.</summary>
public static class CatalogModule
{
    public static IServiceCollection AddCatalogModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTable(CatalogTable.Definition);
        return services;
    }
}
