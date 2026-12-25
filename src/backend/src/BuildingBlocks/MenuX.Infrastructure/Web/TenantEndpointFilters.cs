using MenuX.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Infrastructure.Web;

/// <summary>
/// Authorization by permission, never by role name (doc 03 §2; doc 09 §4 layer L2). The permissions come
/// from the verified membership resolved by the tenant-resolution middleware.
/// </summary>
public static class TenantEndpointFilters
{
    /// <summary>The endpoint needs a selected tenant (X-Tenant-Id header with a verified membership).</summary>
    public static TBuilder RequireTenant<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new TenantScopedEndpoint(null)).AddEndpointFilter(async (context, next) =>
            TenantOf(context.HttpContext).TenantId is null
                ? Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Select a tenant (X-Tenant-Id header).")
                : await next(context).ConfigureAwait(false));

    /// <summary>The endpoint needs a selected tenant and the given permission in it.</summary>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new TenantScopedEndpoint(permission)).AddEndpointFilter(async (context, next) =>
        {
            var tenant = TenantOf(context.HttpContext);
            if (tenant.TenantId is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Select a tenant (X-Tenant-Id header).");
            }

            return tenant.Permissions.Contains(permission)
                ? await next(context).ConfigureAwait(false)
                : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: $"Missing permission '{permission}'.");
        });

    /// <summary>
    /// The endpoint may change a suspended business or one waiting for deletion, which are otherwise read-only
    /// (D8-4: requesting and cancelling a deletion). It checks the status itself.
    /// </summary>
    public static TBuilder AllowWhileReadOnly<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new AllowedWhileReadOnly());

    /// <summary>True if the membership may act on the location (no scope = all locations).</summary>
    public static bool CanAccessLocation(this ITenantContext tenant, Guid locationId)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return tenant.LocationScope is null || tenant.LocationScope.Contains(locationId);
    }

    /// <summary>
    /// D5-8 (doc 13 §1h; refined 2026-12-12): true if the membership may act on something assigned to
    /// <paramref name="locationIds"/>. No scope = all locations. A location-limited member needs a non-empty
    /// set entirely within their scope: an empty set means tenant-wide (e.g. a menu with no locations), which
    /// only unrestricted members may change. Publishing (slice 5c) passes the draft's and the live locations.
    /// </summary>
    public static bool CanAccessAllLocations(this ITenantContext tenant, IEnumerable<Guid> locationIds)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(locationIds);
        if (tenant.LocationScope is not { } scope)
        {
            return true;
        }

        var any = false;
        foreach (var id in locationIds)
        {
            if (!scope.Contains(id))
            {
                return false;
            }

            any = true;
        }

        return any;
    }

    private static ITenantContext TenantOf(HttpContext httpContext) =>
        httpContext.RequestServices.GetRequiredService<ITenantContext>();
}

/// <summary>
/// Endpoint metadata: the endpoint needs a selected tenant (X-Tenant-Id) and optionally a permission.
/// Read by the OpenAPI document so the spec shows the header and the 400/403/404 responses.
/// </summary>
public sealed record TenantScopedEndpoint(string? Permission);

/// <summary>Endpoint metadata: exempt from the read-only gate for suspended and pending-deletion businesses.</summary>
public sealed record AllowedWhileReadOnly;
