using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Export;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Reconciliation;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Hosting;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Options;
using MenuX.Publishing.Application;
using MenuX.Publishing.Contracts;
using MenuX.Publishing.Domain;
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
        services.AddScoped<MenuPreview>();
        services.AddScoped<IMenuPublicationApi, MenuPublicationApi>();

        // QR codes (slice 6e; ADR-11, D6-20…D6-22).
        services.AddOptions<PublicSiteOptions>().BindConfiguration(PublicSiteOptions.Section);
        services.TryAddSingleton<IQrCodeGenerator, RandomQrCodeGenerator>(); // tests may register their own
        services.TryAddSingleton<IQrCodeRegistry, PostgresQrCodeRegistry>();
        services.AddScoped<QrCodeService>();
        services.AddScoped<PublicRouteStorage>();
        services.AddScoped<VersionCleanupSettings>();
        services.AddScoped<SnapshotStorage>(); // the version list reads versions from before slice 7a (D7-8)
        return services;
    }

    /// <summary>
    /// Worker-only: the PUBLISH, ROLLBACK and UNPUBLISH job handler, the projection of commits (marking, manifest builder, LIVE check; slice
    /// 5d), the suspension takedown handler and reconciler (D5-13, D5-17), the location and business-profile events
    /// (D6-14), the scheduled reconciler's sweep (D6-15), and the tenant purge (snapshots and
    /// manifests in the public data bucket, then the table). All handlers run for any tenant status: a suspended
    /// tenant's job must end FAILED and its menus must be taken down.
    /// </summary>
    public static IServiceCollection AddPublishingWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<PublishWorkerOptions>().BindConfiguration(PublishWorkerOptions.Section);
        services.TryAddSingleton<IPublishJobObserver, NoPublishJobObserver>(); // tests may register their own
        services.TryAddSingleton(sp => PublishCommitDynamo.Create(sp.GetRequiredService<IOptions<DynamoOptions>>().Value));
        services.TryAddSingleton<IManifestBuildObserver, NoManifestBuildObserver>();
        services.AddScoped<ManifestStorage>();
        services.AddScoped<PhotoStorage>();
        services.AddScoped<PhotoCopies>();
        services.AddScoped<PublicationLiveness>();
        services.AddSingleton<TakedownReconciler>();
        services.AddMessageHandler<PublishJobHandler>(QueueNames.Publishing, PublishingStore.MessagePublishJobRequested, TenantRequirement.AnyStatus);
        services.AddMessageHandler<ManifestDirtyHandler>(QueueNames.Publishing, PublishingStore.MessageManifestDirty, TenantRequirement.AnyStatus);
        services.AddMessageHandler<LiveCheckHandler>(QueueNames.Publishing, PublishingStore.MessageLiveCheck, TenantRequirement.AnyStatus);
        services.AddMessageHandler<PublicRouteProjectionHandler>(QueueNames.Publishing, PublishingStore.MessagePublicRouteProject, TenantRequirement.AnyStatus);
        services.AddMessageHandler<PublicationCommittedHandler>(QueueNames.Events, PublishingEvents.MenuPublicationCommitted, TenantRequirement.AnyStatus);
        services.AddMessageHandler<TenantStatusChangedHandler>(QueueNames.Events, TenancyEvents.TenantStatusChanged, TenantRequirement.AnyStatus);
        services.AddMessageHandler<LocationChangedHandler>(QueueNames.Events, TenancyEvents.LocationChanged, TenantRequirement.AnyStatus);
        services.AddMessageHandler<TenantProfileChangedHandler>(QueueNames.Events, TenancyEvents.TenantProfileChanged, TenantRequirement.AnyStatus);
        services.AddSingleton<PublishingWorkIndex>();
        services.AddReconcilerSweep<PublishingReconciler>();
        services.AddSingleton<VersionCleanupPlanStore>();
        services.AddReconcilerSweep<VersionCleanupSweep>();
        services.AddMessageHandler<VersionCleanupHandler>(QueueNames.Publishing, PublishingStore.MessageVersionCleanup, TenantRequirement.AnyStatus);
        services.AddSingleton<SnapshotGuard>();
        services.AddSingleton<PublicFilesRebuild>();
        services.AddWorkerCommand<RebuildPublicFilesCommand>();
        services.AddWorkerCommand<RestoreSnapshotsCommand>();
        services.AddSingleton<ITenantDataPurge, PublishingTenantPurge>();
        services.AddSingleton<ITenantDataExport, PublishingTenantExport>();
        return services;
    }
}
