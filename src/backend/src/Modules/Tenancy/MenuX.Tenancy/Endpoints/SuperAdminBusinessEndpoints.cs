using MenuX.Audit.Contracts;
using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Web;
using MenuX.Tenancy.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using NpgsqlTypes;

namespace MenuX.Tenancy.Endpoints;

/// <summary>
/// Suspending and reactivating a business (slice 8e-3, D8-9). Only for Super Admins; the database functions check it again.
/// The reason goes only to the platform audit events, never to the tenant's row, its own audit log, a log line or an event.
/// </summary>
public static class SuperAdminBusinessEndpoints
{
    /// <summary>[A] Long enough for an explanation, short enough to read.</summary>
    public const int MaxReasonLength = 1000;

    private const int PageSize = 50;
    private const string Target = "tenant";
    private const string SuspendedAction = "tenant.suspended";
    private const string ReactivatedAction = "tenant.reactivated";
    private const string ReasonKey = "reason";

    public static IEndpointRouteBuilder MapSuperAdminBusinessEndpoints(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var businesses = api.MapGroup("/platform/businesses").WithTags("Super Admin").RequireSuperAdmin();
        businesses.MapGet("/", ListAsync)
            .WithName("ListBusinesses").WithSummary("Super Admin: businesses by name (first 50; narrow with q, part of the name or web address)")
            .Produces<BusinessListResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        businesses.MapGet("/{businessId:guid}", GetAsync)
            .WithName("GetBusiness").WithSummary("Super Admin: one business with its suspension history and the internal reasons")
            .Produces<BusinessDetailResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        businesses.MapPost("/{businessId:guid}/suspension", SuspendAsync)
            .WithName("SuspendBusiness").WithSummary("Super Admin: suspend a business; the reason is required and internal")
            .Produces<BusinessDetailResponse>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        businesses.MapDelete("/{businessId:guid}/suspension", ReactivateAsync)
            .WithName("ReactivateBusiness").WithSummary("Super Admin: lift the suspension; a requested deletion stays requested")
            .Produces<BusinessDetailResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        return api;
    }

    public sealed record BusinessListResponse(IReadOnlyList<BusinessRow> Items, bool HasMore);

    public sealed record BusinessRow(
        Guid Id, string Slug, string DisplayName, string Status, DateTimeOffset? SuspendedAt, DateTimeOffset? DeletionRequestedAt, DateTimeOffset CreatedAt);

    public sealed record BusinessDetailResponse(BusinessRow Business, IReadOnlyList<SuspensionEvent> History);

    /// <summary><see cref="Action"/>: <c>suspended</c> or <c>reactivated</c>. <see cref="By"/> is null if the account no longer exists.</summary>
    public sealed record SuspensionEvent(DateTimeOffset At, string Action, string? By, string? Reason);

    public sealed record SuspendRequest(string? Reason);

    private static async Task<IResult> ListAsync(PostgresUnitOfWork uow, HttpContext http, string? q, CancellationToken ct)
    {
        NoStore(http);
        var rows = await ReadAsync(uow, null, string.IsNullOrWhiteSpace(q) ? null : q.Trim(), PageSize + 1, ct);
        return Results.Ok(new BusinessListResponse([.. rows.Take(PageSize)], rows.Count > PageSize));
    }

    private static async Task<IResult> GetAsync(
        Guid businessId, PostgresUnitOfWork uow, ISuperAdminAuditLog audit, IIdentityApi identity, HttpContext http, CancellationToken ct) =>
        await DetailAsync(businessId, uow, audit, identity, http, ct);

    private static async Task<IResult> SuspendAsync(
        Guid businessId, SuspendRequest? request, PostgresUnitOfWork uow, ISuperAdminAuditLog audit, IIdentityApi identity,
        ITenantStateCache cache, HttpContext http, CancellationToken ct)
    {
        // Optional for the framework: it reads the body before the Super Admin check, which must answer first (404, not 400).
        var reason = request?.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > MaxReasonLength)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [ReasonKey] = [$"Enter a reason (1–{MaxReasonLength} characters)."] });
        }

        return await ChangeAsync(businessId, suspended: true, reason, uow, audit, identity, cache, http, ct);
    }

    private static Task<IResult> ReactivateAsync(
        Guid businessId, PostgresUnitOfWork uow, ISuperAdminAuditLog audit, IIdentityApi identity, ITenantStateCache cache, HttpContext http, CancellationToken ct) =>
        ChangeAsync(businessId, suspended: false, null, uow, audit, identity, cache, http, ct);

    /// <summary>The change and its audit event are one transaction (committed by the /api filter): never one without the other.</summary>
    private static async Task<IResult> ChangeAsync(
        Guid businessId, bool suspended, string? reason, PostgresUnitOfWork uow, ISuperAdminAuditLog audit, IIdentityApi identity,
        ITenantStateCache cache, HttpContext http, CancellationToken ct)
    {
        var (connection, transaction) = uow.GetOrStart();
        await using (var command = new NpgsqlCommand("SELECT tenancy.super_admin_set_suspension(@t, @s)", connection, transaction))
        {
            command.Parameters.AddWithValue("t", businessId);
            command.Parameters.AddWithValue("s", suspended);
            switch (await command.ExecuteScalarAsync(ct) as string)
            {
                case "changed":
                    break;
                case "unchanged":
                    return suspended
                        ? Refuse("already_suspended", "This business is already suspended.")
                        : Refuse("not_suspended", "This business isn't suspended.");
                case "not_possible":
                    return Refuse("not_possible", "This business isn't active yet, or it is being erased.");
                default:
                    return Results.Problem(statusCode: StatusCodes.Status404NotFound);
            }
        }

        await audit.RecordAsync(new AuditEntry(suspended ? SuspendedAction : ReactivatedAction, Target, businessId.ToString(),
            reason is null ? null : new Dictionary<string, string?> { [ReasonKey] = reason }), ct);

        // The response starts after the commit. This server applies the new status at once, others within 60 s.
        http.Response.OnStarting(() =>
        {
            cache.Forget(businessId);
            return Task.CompletedTask;
        });
        return await DetailAsync(businessId, uow, audit, identity, http, ct);
    }

    private static async Task<IResult> DetailAsync(
        Guid businessId, PostgresUnitOfWork uow, ISuperAdminAuditLog audit, IIdentityApi identity, HttpContext http, CancellationToken ct)
    {
        NoStore(http);
        if (await ReadAsync(uow, businessId, null, 1, ct) is not [var business])
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound);
        }

        var events = (await audit.ListAsync(Target, businessId.ToString(), 100, ct))
            .Where(e => e.Action is SuspendedAction or ReactivatedAction).ToList();
        var names = await identity.GetNamesForSuperAdminAsync([.. events.Select(e => e.ActorId).Distinct()], ct);
        return Results.Ok(new BusinessDetailResponse(business, [.. events.Select(e => new SuspensionEvent(
            e.OccurredAt, e.Action == SuspendedAction ? "suspended" : "reactivated", names.GetValueOrDefault(e.ActorId), e.Metadata.GetValueOrDefault(ReasonKey)))]));
    }

    private static async Task<List<BusinessRow>> ReadAsync(PostgresUnitOfWork uow, Guid? id, string? search, int limit, CancellationToken ct)
    {
        var (connection, transaction) = uow.GetOrStart();
        await using var command = new NpgsqlCommand(
            "SELECT id, slug, display_name, status, suspended_at, deletion_requested_at, created_at FROM tenancy.super_admin_tenants(@id, @q, @limit)", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = (object?)id ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("q", NpgsqlDbType.Text) { Value = (object?)search ?? DBNull.Value });
        command.Parameters.AddWithValue("limit", limit);
        var rows = new List<BusinessRow>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new BusinessRow(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5), reader.GetFieldValue<DateTimeOffset>(6)));
        }

        return rows;
    }

    private static void NoStore(HttpContext http) => http.Response.Headers.CacheControl = "no-store";

    private static IResult Refuse(string code, string title) =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
