using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Storage;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Options;
using MenuX.Publishing.Application;
using MenuX.Publishing.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MenuX.Publishing;

/// <summary>Registers the Publishing module (ADR-10). Needs AddMenuXDynamo and AddMenuXS3 in the host.</summary>
public static class PublishingModule
{
    /// <summary>Module key of the publishing purge in <c>tenant_deletion_module_status</c>.</summary>
    public const string PurgeModuleKey = "publishing";

    public static IServiceCollection AddPublishingModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDynamoTable(PublishingTable.Definition);
        services.AddS3Bucket(PublishingTable.PublicDataBucket);
        services.AddScoped<TenantFencedCommit>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<PublishingStore>();
        services.AddScoped<PublishRequestService>();
        return services;
    }

    /// <summary>
    /// Worker-only (slice 5c): the PUBLISH job handler, the suspension takedown handler and reconciler (D5-13,
    /// D5-17), the placeholder for <c>ManifestDirty</c> until the builder (5d), and the tenant purge (snapshots in
    /// the public data bucket, then the table). The job and takedown handlers run for any tenant status: a
    /// suspended tenant's job must end FAILED and its menus must be taken down.
    /// </summary>
    public static IServiceCollection AddPublishingWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<PublishWorkerOptions>().BindConfiguration(PublishWorkerOptions.Section);
        services.TryAddSingleton<IPublishJobObserver, NoPublishJobObserver>(); // tests may register their own
        services.TryAddSingleton(sp => PublishCommitDynamo.Create(sp.GetRequiredService<IOptions<DynamoOptions>>().Value));
        services.AddScoped<SnapshotStorage>();
        services.AddSingleton<TakedownReconciler>();
        services.AddMessageHandler<PublishJobHandler>(QueueNames.Publishing, PublishingStore.MessagePublishJobRequested, TenantRequirement.AnyStatus);
        services.AddMessageHandler<ManifestDirtyPendingBuilderHandler>(QueueNames.Publishing, PublishingStore.MessageManifestDirty, TenantRequirement.AnyStatus);
        services.AddMessageHandler<TenantStatusChangedHandler>(QueueNames.Events, TenancyEvents.TenantStatusChanged, TenantRequirement.AnyStatus);
        services.AddSingleton<ITenantDataPurge, PublishingTenantPurge>();
        return services;
    }
}
