using MenuX.Audit.Contracts;
using MenuX.Infrastructure.Tenancy;
using MenuX.Infrastructure.Web;
using MenuX.Tenancy.Deletion;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;

namespace MenuX.Tenancy.Endpoints;

/// <summary>
/// Tenant Deletion Monitor (slice 8e-4, D8-7): read-only. Nothing here can retry, start, cancel or change a deletion.
/// Opening a page is recorded; the page's automatic refresh isn't; the server decides which one it is.
/// </summary>
public static class SuperAdminDeletionEndpoints
{
    private const int MaxRows = 200;

    /// <summary>[A] A page that hasn't refreshed (every 15 seconds) for this long counts as opened again.</summary>
    private static readonly TimeSpan OpenPage = TimeSpan.FromMinutes(1);

    public static IEndpointRouteBuilder MapSuperAdminDeletionEndpoints(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var deletions = api.MapGroup("/platform/deletions").WithTags("Super Admin").RequireSuperAdmin();
        deletions.MapGet("/", ListAsync)
            .WithName("ListDeletions").WithSummary("Super Admin: progress of all business deletions, open ones first, then the latest completed ones")
            .Produces<DeletionListResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        deletions.MapGet("/{businessId:guid}", GetAsync)
            .WithName("GetDeletion").WithSummary("Super Admin: one business deletion with its stages; a completed one shows only its dates")
            .Produces<BusinessDeletion>().ProducesProblem(StatusCodes.Status404NotFound);
        return api;
    }

    public sealed record DeletionListResponse(IReadOnlyList<DeletionRow> Items, bool HasMore);

    public sealed record DeletionRow(
        Guid BusinessId, string? Name, string State, bool NeedsAttention, DateTimeOffset RequestedAt, DateTimeOffset EraseAfter,
        DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, int StagesDone, int StagesTotal);

    private static async Task<IResult> ListAsync(
        DeletionMonitor monitor, ISuperAdminAuditLog audit, ITenantContext user, IMemoryCache cache, HttpContext http, CancellationToken ct, bool refresh = false)
    {
        http.Response.Headers.CacheControl = "no-store";
        var rows = await monitor.ReadAsync(null, MaxRows + 1, ct);
        await RecordAsync(audit, user, cache, http, null, refresh, ct);
        return Results.Ok(new DeletionListResponse(
            [.. rows.Take(MaxRows).OrderByDescending(d => d.NeedsAttention).ThenBy(d => Order(d.State)) // stable: the dates stay in order
                .Select(d => new DeletionRow(d.BusinessId, d.Name, d.State, d.NeedsAttention, d.RequestedAt, d.EraseAfter, d.StartedAt, d.CompletedAt,
                    d.Stages.Count(s => s.State == DeletionStageStates.Done), d.Stages.Count))],
            rows.Count > MaxRows));
    }

    private static async Task<IResult> GetAsync(
        Guid businessId, DeletionMonitor monitor, ISuperAdminAuditLog audit, ITenantContext user, IMemoryCache cache, HttpContext http, CancellationToken ct, bool refresh = false)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await monitor.ReadAsync(businessId, 1, ct) is not [var deletion])
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound);
        }

        await RecordAsync(audit, user, cache, http, businessId, refresh, ct);
        return Results.Ok(deletion);
    }

    private static int Order(string state) => state switch
    {
        DeletionStates.Completed => 2,
        DeletionStates.Waiting => 1,
        _ => 0,
    };

    /// <summary>
    /// <paramref name="refresh"/> is only a hint from the browser. It is believed only if this API recorded the same person
    /// opening the same page and that page has kept refreshing since. Otherwise the read is recorded like an opening, also
    /// after a restart or on another API instance: rather one event too many than one missing.
    /// </summary>
    private static async Task RecordAsync(
        ISuperAdminAuditLog audit, ITenantContext user, IMemoryCache cache, HttpContext http, Guid? businessId, bool refresh, CancellationToken ct)
    {
        var key = (nameof(SuperAdminDeletionEndpoints), user.UserId, businessId);
        if (refresh && user.UserId is not null && cache.TryGetValue(key, out _)) // the read extends the time
        {
            return;
        }

        await audit.RecordAsync(new AuditEntry("deletion_monitor.opened", "tenant_deletion", businessId?.ToString(), null), ct);
        http.Response.OnStarting(() => // after the commit: only a stored event counts
        {
            if (http.Response.StatusCode < 400)
            {
                cache.Set(key, true, new MemoryCacheEntryOptions { SlidingExpiration = OpenPage });
            }

            return Task.CompletedTask;
        });
    }
}
