using MenuX.Media.Infrastructure;
using MenuX.Infrastructure.Dynamo;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Media;

/// <summary>Registers the Media module. Needs AddMenuXDynamo in the host.</summary>
public static class MediaModule
{
    public static IServiceCollection AddMediaModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTable(MediaTable.Definition);
        return services;
    }
}
