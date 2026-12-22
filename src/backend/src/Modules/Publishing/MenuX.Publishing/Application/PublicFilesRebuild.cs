using MenuX.Infrastructure.Tenancy;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MenuX.Publishing.Application;

/// <summary>What one rebuild request marked.</summary>
/// <param name="Businesses">Businesses whose locations were looked at.</param>
/// <param name="Locations">Locations marked for a rebuild.</param>
/// <param name="SkippedBusiness">Set when the one requested business was not rebuilt, with the reason.</param>
/// <summary><see cref="RouteFiles"/>: QR and route files requested again (slice 6e).</summary>
public sealed record PublicFilesRebuildResult(int Businesses, int Locations, string? SkippedBusiness = null, int RouteFiles = 0);

/// <summary>
/// Rebuilds the public files from the authoritative state (slice 6d, D6-17; doc 10 §12.2 group 5): marks every location
/// that has a public manifest for a rebuild, so the normal builder writes it again through the usual message. Used
/// after public files were lost or damaged; started by hand with the worker command <c>rebuild-public-files</c>, for
/// every business or one. No HTTP endpoint.
/// <list type="bullet">
/// <item><b>Idempotent:</b> marking adds a generation; running it twice only rebuilds twice, with the same result.</item>
/// <item><b>Tenant-safe:</b> business IDs come from the tenant registry, each location is marked in a scope of its own
/// business, and a business being or already deleted is skipped (its purge removes the files on purpose).</item>
/// <item>Only locations that already have a <c>MANIFEST</c> item: a location that was never published gets no new
/// public file. Suspended businesses are included: their rebuilt files stay taken down.</item>
/// <item>Snapshots are not rebuilt (they can't be, D6-16): see <see cref="SnapshotGuard"/>.</item>
/// </list>
/// </summary>
public sealed partial class PublicFilesRebuild(IServiceScopeFactory scopes, TimeProvider clock, ILogger<PublicFilesRebuild> logger)
{
    public const string MarkReason = "rebuild_public_files";

    /// <summary>
    /// Marks the locations of one business (<paramref name="tenantId"/>) or of all; <paramref name="includeTenant"/>
    /// limits "all" (tests sharing one database), the command never passes it.
    /// </summary>
    public async Task<PublicFilesRebuildResult> RunAsync(Guid? tenantId, CancellationToken ct, Func<Guid, bool>? includeTenant = null)
    {
        IReadOnlyList<TenantStatusSnapshot> tenants;
        var listing = scopes.CreateAsyncScope();
        await using (listing.ConfigureAwait(false))
        {
            var tenancy = listing.ServiceProvider.GetRequiredService<ITenancyApi>();
            tenants = await tenancy.ListTenantsForReconcilerAsync(ct).ConfigureAwait(false); // never deleting or deleted
            if (tenantId is Guid one && tenants.All(t => t.TenantId != one))
            {
                var status = await tenancy.GetTenantStatusAsync(one, ct).ConfigureAwait(false);
                var reason = status is null ? "not found" : $"status {status.Status}";
                LogSkipped(logger, one, reason);
                return new PublicFilesRebuildResult(0, 0, reason);
            }
        }

        var businesses = 0;
        var locations = 0;
        var routeFiles = 0;
        foreach (var tenant in tenants.Where(t => (tenantId is null || t.TenantId == tenantId) && (includeTenant?.Invoke(t.TenantId) ?? true)))
        {
            businesses++;
            var scope = PlatformTenantScope.Create(scopes, tenant.TenantId); // a tenant ID from the registry
            await using (scope.ConfigureAwait(false))
            {
                var store = scope.ServiceProvider.GetRequiredService<PublishingStore>();
                var tenancy = scope.ServiceProvider.GetRequiredService<ITenancyApi>();
                foreach (var location in await tenancy.ListPublicLocationStatesAsync(tenant.TenantId, ct).ConfigureAwait(false))
                {
                    if (await store.GetManifestAsync(location.LocationId, ct).ConfigureAwait(false) is null)
                    {
                        continue; // never had a public file
                    }

                    // Checked again just before the write: a business whose deletion started meanwhile is left alone.
                    if (await tenancy.GetTenantStatusAsync(tenant.TenantId, ct).ConfigureAwait(false) is not { IsDeletingOrDeleted: false })
                    {
                        break;
                    }

                    await store.MarkManifestDirtyAsync(location.LocationId, MarkReason, clock.GetUtcNow(), ct).ConfigureAwait(false);
                    locations++;
                }

                // QR and route files (slice 6e): each existing item writes its file again, from its current state.
                foreach (var key in await store.ListPublicRouteItemsAsync(ct).ConfigureAwait(false))
                {
                    if (await tenancy.GetTenantStatusAsync(tenant.TenantId, ct).ConfigureAwait(false) is not { IsDeletingOrDeleted: false })
                    {
                        break;
                    }

                    if (await store.TryRequestProjectionAsync(key, clock.GetUtcNow(), ct).ConfigureAwait(false))
                    {
                        routeFiles++;
                    }
                }
            }
        }

        LogRebuild(logger, businesses, locations, routeFiles);
        return new PublicFilesRebuildResult(businesses, locations, RouteFiles: routeFiles);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Public-file rebuild: {Locations} location(s) of {Businesses} business(es) marked, {RouteFiles} QR/route file(s) requested")]
    private static partial void LogRebuild(ILogger logger, int businesses, int locations, int routeFiles);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Public-file rebuild of tenant {TenantId} skipped: {Reason}")]
    private static partial void LogSkipped(ILogger logger, Guid tenantId, string reason);
}
