using MenuX.Audit.Contracts;
using MenuX.Infrastructure.Web;
using MenuX.Tenancy.Deletion;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace MenuX.Tenancy.Endpoints;

/// <summary>
/// Tenant Deletion Monitor (slice 8e-4, D8-7): read-only. Nothing here can retry, start, cancel or change a deletion.
/// Opening a page is recorded; the page's automatic refresh (<c>refresh=true</c>) isn't.
/// </summary>
public static class SuperAdminDeletionEndpoints
{
    private const int MaxRows = 200;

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
        DeletionMonitor monitor, ISuperAdminAuditLog audit, HttpContext http, CancellationToken ct, bool refresh = false)
    {
        http.Response.Headers.CacheControl = "no-store";
        var rows = await monitor.ReadAsync(null, MaxRows + 1, ct);
        await RecordAsync(audit, null, refresh, ct);
        return Results.Ok(new DeletionListResponse(
            [.. rows.Take(MaxRows).OrderByDescending(d => d.NeedsAttention).ThenBy(d => Order(d.State)) // stable: the dates stay in order
                .Select(d => new DeletionRow(d.BusinessId, d.Name, d.State, d.NeedsAttention, d.RequestedAt, d.EraseAfter, d.StartedAt, d.CompletedAt,
                    d.Stages.Count(s => s.State == DeletionStageStates.Done), d.Stages.Count))],
            rows.Count > MaxRows));
    }

    private static async Task<IResult> GetAsync(
        Guid businessId, DeletionMonitor monitor, ISuperAdminAuditLog audit, HttpContext http, CancellationToken ct, bool refresh = false)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await monitor.ReadAsync(businessId, 1, ct) is not [var deletion])
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound);
        }

        await RecordAsync(audit, businessId, refresh, ct);
        return Results.Ok(deletion);
    }

    private static int Order(string state) => state switch
    {
        DeletionStates.Completed => 2,
        DeletionStates.Waiting => 1,
        _ => 0,
    };

    private static Task RecordAsync(ISuperAdminAuditLog audit, Guid? businessId, bool refresh, CancellationToken ct) =>
        refresh ? Task.CompletedTask : audit.RecordAsync(new AuditEntry("deletion_monitor.opened", "tenant_deletion", businessId?.ToString(), null), ct);
}
