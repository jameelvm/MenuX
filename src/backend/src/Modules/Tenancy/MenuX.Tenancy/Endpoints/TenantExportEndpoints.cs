using Amazon.S3;
using MenuX.Audit.Contracts;
using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Tenancy;
using MenuX.Infrastructure.Web;
using MenuX.Tenancy.Contracts;
using MenuX.Tenancy.Deletion;
using MenuX.Tenancy.Domain;
using MenuX.Tenancy.Export;
using MenuX.Tenancy.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Tenancy.Endpoints;

/// <summary>An export. <see cref="ExpiresAt"/>: when the file is deleted (only for <c>ready</c> and <c>expired</c>).</summary>
public sealed record TenantExportResponse(
    Guid Id, string Status, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt, DateTimeOffset? ExpiresAt, long? SizeBytes);

/// <summary>A download link. Anyone who has it can download the file until it expires.</summary>
public sealed record TenantExportLinkResponse(string Url, DateTimeOffset ExpiresAt);

/// <summary>
/// Exporting a business's data (D8-2, D8-3): only the owner of the whole business, also while it is suspended or waiting
/// for its deletion. The worker prepares the file; the API never reads the business's data for it (doc 09 §4.3).
/// </summary>
internal static class TenantExportEndpoints
{
    private const string Columns = "id, status, requested_at, completed_at, expires_at, size_bytes, attempts, expires_at <= now()";

    public static void MapTenantExportEndpoints(this IEndpointRouteBuilder tenancy)
    {
        tenancy.MapPost("/tenant/exports", RequestAsync).RequirePermission(Permissions.TenantExport).AllowWhileReadOnly()
            .WithName("RequestTenantExport").WithSummary("Prepare a ZIP file with the business's data and original photos; returns the running export if there is one")
            .Produces<TenantExportResponse>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status409Conflict);
        tenancy.MapGet("/tenant/exports", ListAsync).RequirePermission(Permissions.TenantExport)
            .WithName("ListTenantExports").WithSummary("The latest exports of the business, newest first")
            .Produces<List<TenantExportResponse>>();
        tenancy.MapPost("/tenant/exports/{exportId:guid}/link", CreateLinkAsync).RequirePermission(Permissions.TenantExport).AllowWhileReadOnly()
            .WithName("CreateTenantExportLink").WithSummary("A download link for a finished export, valid for 24 hours at most")
            .Produces<TenantExportLinkResponse>().ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> RequestAsync(
        TenancyDbContext db, ITenantContext tenant, PostgresUnitOfWork uow, IAuditLog audit, IOptions<TenantExportOptions> options, CancellationToken ct)
    {
        if (await RefuseAsync(db, tenant, ct) is { } refusal)
        {
            return refusal;
        }

        var (connection, transaction) = uow.GetOrStart();
        var id = Guid.CreateVersion7();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO tenancy.tenant_exports (tenant_id, id, requested_by, next_attempt_at) VALUES (@t, @id, @by, now() + @again)
            ON CONFLICT (tenant_id) WHERE status IN ('pending', 'running') DO NOTHING
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("t", tenant.TenantId!.Value);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("by", (object?)tenant.UserId ?? DBNull.Value);
            insert.Parameters.AddWithValue("again", options.Value.RequeueAfter);
            if (await insert.ExecuteNonQueryAsync(ct) == 1)
            {
                await OutboxWriter.WriteAsync(connection, transaction, TenancyOutbox.Schema,
                    new OutboundMessage(QueueNames.Tenancy, TenantExportFiles.MessageType, tenant.TenantId, new TenantExportTask(id)), ct);
                await audit.RecordAsync(new AuditEntry("tenant.export_requested", "tenant_export", id.ToString()), ct);
            }
        }

        // The new one, or the one that is already being prepared (a second click, another tab).
        var latest = await ReadAsync(uow, tenant.TenantId.Value, null, 1, ct);
        return Results.Accepted("/api/tenant/exports", latest[0].Response);
    }

    private static async Task<IResult> ListAsync(TenancyDbContext db, ITenantContext tenant, PostgresUnitOfWork uow, CancellationToken ct) =>
        await RefuseAsync(db, tenant, ct) is { } refusal
            ? refusal
            : Results.Ok((await ReadAsync(uow, tenant.TenantId!.Value, null, 10, ct)).Select(e => e.Response).ToList());

    private static async Task<IResult> CreateLinkAsync(
        Guid exportId, TenancyDbContext db, ITenantContext tenant, PostgresUnitOfWork uow, IAuditLog audit,
        IAmazonS3 s3, IOptions<S3Options> s3Options, IOptions<TenantExportOptions> options, HttpContext http, CancellationToken ct)
    {
        var tenantId = tenant.TenantId!.Value;
        var export = (await ReadAsync(uow, tenantId, exportId, 1, ct)).FirstOrDefault();
        if (export is null)
        {
            return Results.NotFound();
        }

        if (await RefuseAsync(db, tenant, ct) is { } refusal)
        {
            return refusal;
        }

        if (export.Response is not { Status: "ready", ExpiresAt: { } fileEnds })
        {
            return export.Response.Status == "expired"
                ? Conflict("export_expired", "This export was deleted. Prepare a new one.")
                : Conflict("export_not_ready", "This export isn't ready.");
        }

        var now = DateTimeOffset.UtcNow;
        var expires = now + options.Value.LinkLifetime < fileEnds ? now + options.Value.LinkLifetime : fileEnds;
        var slug = await db.Tenants.Where(t => t.Id == tenantId).Select(t => t.Slug).SingleAsync(ct);
        var url = S3Presigner.PresignDownload(s3, s3Options.Value, TenantExportFiles.Bucket, TenantExportFiles.Key(tenantId, exportId, export.Attempt),
            $"menux-{slug}-{export.Response.CompletedAt:yyyy-MM-dd}.zip", expires.UtcDateTime);
        await audit.RecordAsync(new AuditEntry("tenant.export_link_created", "tenant_export", exportId.ToString()), ct);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new TenantExportLinkResponse(S3Presigner.ForBrowser(url, options.Value.DownloadBaseUrl), expires));
    }

    /// <summary>The file covers the whole business, so a member limited to some locations can't have it (D5-8).</summary>
    private static async Task<IResult?> RefuseAsync(TenancyDbContext db, ITenantContext tenant, CancellationToken ct)
    {
        if (tenant.LocationScope is not null)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only an owner of the whole business can do this.");
        }

        // Read here, not from the 60-second cache: once erasing has started, nothing new may be stored.
        var status = await db.Tenants.Where(t => t.Id == tenant.TenantId).Select(t => t.Status).SingleOrDefaultAsync(ct);
        return status switch
        {
            null => Results.NotFound(),
            TenantStatuses.Deleting or TenantStatuses.Deleted => Conflict("deletion_started", "The business is already being erased."),
            _ => null,
        };
    }

    private static IResult Conflict(string code, string title) =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    private sealed record StoredExport(TenantExportResponse Response, int Attempt);

    private static async Task<List<StoredExport>> ReadAsync(PostgresUnitOfWork uow, Guid tenantId, Guid? exportId, int limit, CancellationToken ct)
    {
        var (connection, transaction) = uow.GetOrStart();
#pragma warning disable CA2100 // Constant SQL; values are parameters.
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM tenancy.tenant_exports
            WHERE tenant_id = @t AND (@id IS NULL OR id = @id) ORDER BY id DESC LIMIT @limit
            """, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)exportId ?? DBNull.Value });
        command.Parameters.AddWithValue("limit", limit);
        var exports = new List<StoredExport>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            // The file may be deleted a few minutes after its end; for the owner it is gone from then on.
            var ended = !reader.IsDBNull(7) && reader.GetBoolean(7);
            var status = reader.GetString(1);
            exports.Add(new StoredExport(new TenantExportResponse(
                reader.GetGuid(0), status == "ready" && ended ? "expired" : status, reader.GetFieldValue<DateTimeOffset>(2),
                Time(reader, 3), Time(reader, 4), reader.IsDBNull(5) ? null : reader.GetInt64(5)), reader.GetInt32(6)));
        }

        return exports;
    }

    private static DateTimeOffset? Time(NpgsqlDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);
}
