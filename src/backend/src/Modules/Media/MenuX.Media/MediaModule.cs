using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Export;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Storage;
using MenuX.Media.Application;
using MenuX.Media.Contracts;
using MenuX.Media.Infrastructure;
using MenuX.Media.Processing;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Media;

/// <summary>Registers the Media module. Needs AddMenuXDynamo and AddMenuXS3 in the host.</summary>
public static class MediaModule
{
    public const string PurgeModuleKey = MediaTenantPurge.Key;

    public static IServiceCollection AddMediaModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTable(MediaTable.Definition);
        services.AddS3Bucket(MediaTable.Bucket);
        services.AddOptions<MediaOptions>().BindConfiguration(MediaOptions.Section);
        services.AddScoped<MediaStore>();
        services.AddScoped<IStorageEntitlement, PlanStorageEntitlement>();
        services.AddScoped<MediaService>();
        services.AddScoped<MediaUsageReconciler>();
        services.AddScoped<IMediaApi, MediaApi>();
        return services;
    }

    /// <summary>Worker-only parts (needs AddMenuXSqs): the processing handler and the tenant purge (S3 objects + items).</summary>
    public static IServiceCollection AddMediaWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddMessageHandler<ProcessAssetHandler>(QueueNames.Media, MediaStore.MessageProcessAsset);
        services.AddSingleton<ITenantDataPurge, MediaTenantPurge>();
        services.AddSingleton<ITenantDataExport, MediaTenantExport>();
        return services;
    }
}
