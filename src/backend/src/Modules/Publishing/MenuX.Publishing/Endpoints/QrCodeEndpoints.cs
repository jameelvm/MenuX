using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Web;
using MenuX.Publishing.Application;
using MenuX.Publishing.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace MenuX.Publishing.Endpoints;

/// <summary>Body of <c>POST /locations/{id}/qr-codes</c>: the venue's short name for the code ("Table 4").</summary>
public sealed record CreateQrCodeRequest(string? Name);

/// <summary>A QR code: <c>url</c> is the address it encodes; <c>status</c> ACTIVE or REVOKED (permanent).</summary>
public sealed record QrCodeResponse(
    string Code, Guid LocationId, string Name, string Status, string Url, DateTimeOffset CreatedAt, Guid CreatedBy,
    DateTimeOffset? RevokedAt, Guid? RevokedBy);

public sealed record QrCodeListResponse(IReadOnlyList<QrCodeResponse> Codes);

/// <summary>
/// QR codes (slice 6e; ADR-11 accepted 2026-12-21; D6-20…D6-22). Listing and images: any member of the business.
/// Creating and revoking: <c>qr.manage</c> and the location in the member's scope. New codes are limited per business per
/// hour (D6-21). A code points to a location; no menu or table codes in MVP-1.
/// </summary>
public static class QrCodeEndpoints
{
    public static IEndpointRouteBuilder MapQrCodeEndpoints(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var location = api.MapGroup("/locations/{locationId:guid}/qr-codes").WithTags("QR codes");
        location.MapGet("", ListAsync).RequireTenant()
            .WithName("ListQrCodes").WithSummary("The location's QR codes, newest first")
            .Produces<QrCodeListResponse>();
        location.MapPost("", CreateAsync).RequirePermission(Permissions.QrManage).RequireRateLimit(RateLimits.QrCreate)
            .WithName("CreateQrCode").WithSummary("Create a QR code for the location (header Idempotency-Key; 201 new, 200 the same request again)")
            .Produces<QrCodeResponse>(StatusCodes.Status201Created).Produces<QrCodeResponse>()
            .ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        var code = api.MapGroup("/qr-codes/{code}").WithTags("QR codes");
        code.MapPost("/revoke", RevokeAsync).RequirePermission(Permissions.QrManage)
            .WithName("RevokeQrCode").WithSummary("Revoke a QR code for good (guests then see that it is no longer valid; a repeat returns the revoked code)")
            .Produces<QrCodeResponse>().ProducesProblem(StatusCodes.Status403Forbidden);
        code.MapGet("/image", ImageAsync).RequireTenant()
            .WithName("GetQrCodeImage").WithSummary("The printable image of an active QR code (?format=svg|png&size=128–2048)")
            .Produces(StatusCodes.Status200OK, contentType: "image/svg+xml").Produces(StatusCodes.Status200OK, contentType: "image/png")
            .ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        return api;
    }

    private static async Task<IResult> ListAsync(Guid locationId, QrCodeService qr, CancellationToken ct)
    {
        var result = await qr.ListAsync(locationId, ct);
        return result.Outcome == QrOutcome.NotFound
            ? Results.NotFound()
            : Results.Ok(new QrCodeListResponse([.. result.Codes!.Select(c => ToResponse(c, qr))]));
    }

    private static async Task<IResult> CreateAsync(
        Guid locationId, [FromHeader(Name = PublishingEndpoints.IdempotencyHeader)] string? idempotencyKey, CreateQrCodeRequest? request,
        QrCodeService qr, CancellationToken ct)
    {
        var result = await qr.CreateAsync(locationId, request?.Name, idempotencyKey, ct);
        return result.Outcome switch
        {
            QrOutcome.Created => Results.Json(ToResponse(result.Code!, qr), statusCode: StatusCodes.Status201Created),
            QrOutcome.Existing => Results.Ok(ToResponse(result.Code!, qr)),
            _ => Refusal(result),
        };
    }

    private static async Task<IResult> RevokeAsync(string code, QrCodeService qr, CancellationToken ct)
    {
        var result = await qr.RevokeAsync(code, ct);
        return result.Outcome == QrOutcome.Ok ? Results.Ok(ToResponse(result.Code!, qr)) : Refusal(result);
    }

    private static async Task<IResult> ImageAsync(string code, string? format, int? size, QrCodeService qr, CancellationToken ct)
    {
        var (result, image) = await qr.ImageAsync(code, format, size, ct);
        return image is not null ? Results.File(image.Content, image.ContentType, image.FileName) : Refusal(result);
    }

    private static IResult Refusal(QrResult result) => result.Outcome switch
    {
        QrOutcome.NotFound => Results.NotFound(),
        QrOutcome.Forbidden => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "This location is outside your access."),
        QrOutcome.Invalid => Results.ValidationProblem(result.Errors!),
        QrOutcome.KeyReused => Problem(StatusCodes.Status422UnprocessableEntity, "idempotency_key_reused",
            "This Idempotency-Key was already used for a different request. Use a new key."),
        QrOutcome.Revoked => Problem(StatusCodes.Status409Conflict, "qr_revoked", "This QR code was revoked, so it can't be printed. Create a new one."),
        _ => throw new InvalidOperationException($"Unhandled outcome {result.Outcome}."),
    };

    private static QrCodeResponse ToResponse(QrCode code, QrCodeService qr) => new(
        code.Code, code.LocationId, code.Name, code.Status, qr.UrlOf(code.Code), code.CreatedAt, code.CreatedBy, code.RevokedAt, code.RevokedBy);

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
