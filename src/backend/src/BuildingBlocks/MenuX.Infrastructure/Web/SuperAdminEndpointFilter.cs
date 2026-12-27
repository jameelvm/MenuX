using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Infrastructure.Web;

/// <summary>Whether the signed-in person is a Super Admin (D8-7). Implemented by the Identity module.</summary>
public interface ISuperAdminCheck
{
    /// <summary>Read from the database every time, so removing someone works at once.</summary>
    Task<bool> IsSuperAdminAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The Super Admin check (D8-7). Every route under <c>/api/platform</c> needs it (checked by SuperAdminTests). It gives no
/// access to a business: tenant endpoints still need a membership.
/// </summary>
public static class SuperAdminEndpointFilter
{
    /// <summary>Anyone who isn't a Super Admin gets the same 404 as for an address that doesn't exist.</summary>
    public static TBuilder RequireSuperAdmin<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new SuperAdminEndpoint()).AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            return await http.RequestServices.GetRequiredService<ISuperAdminCheck>().IsSuperAdminAsync(http.RequestAborted).ConfigureAwait(false)
                ? await next(context).ConfigureAwait(false)
                : Results.Problem(statusCode: StatusCodes.Status404NotFound);
        });
}

/// <summary>Endpoint metadata: only for Super Admins.</summary>
public sealed record SuperAdminEndpoint;
