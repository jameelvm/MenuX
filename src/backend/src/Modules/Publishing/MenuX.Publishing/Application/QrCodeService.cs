using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MenuX.Audit.Contracts;
using MenuX.Infrastructure.Tenancy;
using MenuX.Infrastructure.Web;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Options;
using QRCoder;

namespace MenuX.Publishing.Application;

/// <summary>Settings of the public site (section <c>PublicSite</c>): the address printed in QR codes.</summary>
public sealed class PublicSiteOptions
{
    public const string Section = "PublicSite";

    /// <summary>
    /// The public hostname's base address, e.g. <c>https://menus.example</c> (not chosen yet; local value in
    /// development settings). QR codes encode <c>{BaseUrl}/q/{code}</c>.
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;
}

public enum QrOutcome
{
    Ok,
    Created,
    Existing,
    Invalid,
    NotFound,
    Forbidden,
    KeyReused,
    Revoked,
}

public sealed record QrResult(QrOutcome Outcome, QrCode? Code = null, IReadOnlyList<QrCode>? Codes = null, Dictionary<string, string[]>? Errors = null);

/// <summary>A generated QR image.</summary>
public sealed record QrImage(byte[] Content, string ContentType, string FileName);

/// <summary>
/// QR codes of a location (slice 6e; ADR-11 accepted 2026-12-21; D6-20…D6-22). Reads: any member of the business.
/// Changes: <c>qr.manage</c> (endpoint) and the location in the member's scope (D5-8). Order 404 → 403 → 400 → 422, no
/// side effects on a refusal. A new code is reserved in the permanent hash registry before it is stored.
/// </summary>
public sealed partial class QrCodeService(
    PublishingStore store, IQrCodeRegistry registry, IQrCodeGenerator generator, ITenancyApi tenancy, ITenantContext tenant,
    IAuditLog audit, IOptions<PublicSiteOptions> site, TimeProvider clock)
{
    /// <summary>Attempts to find a code the registry has never seen; with 128 random bits one is practically always enough.</summary>
    public const int MaxReserveAttempts = 5;

    public const int MinImageSize = 128;
    public const int MaxImageSize = 2048;

    public async Task<QrResult> ListAsync(Guid locationId, CancellationToken ct)
    {
        if (!await tenancy.LocationsBelongToTenantAsync([locationId], ct).ConfigureAwait(false))
        {
            return new(QrOutcome.NotFound);
        }

        return new(QrOutcome.Ok, Codes: await store.ListQrCodesAsync(locationId, ct).ConfigureAwait(false));
    }

    public async Task<QrResult> CreateAsync(Guid locationId, string? name, string? idempotencyKey, CancellationToken ct)
    {
        var tenantId = store.TenantId;
        var route = await tenancy.GetLocationRouteAsync(tenantId, locationId, ct).ConfigureAwait(false);
        if (route is null)
        {
            return new(QrOutcome.NotFound);
        }

        if (!tenant.CanAccessLocation(locationId))
        {
            return new(QrOutcome.Forbidden);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var normalized = QrCodes.NormalizeName(name);
        if (normalized is null)
        {
            errors["name"] = [$"Required: 1–{QrCodes.MaxNameLength} characters, e.g. \"Table 4\"."];
        }

        if (idempotencyKey is null || !KeyPattern().IsMatch(idempotencyKey))
        {
            errors["Idempotency-Key"] = ["Required header: 8–64 characters, letters, digits, '-' or '_'."];
        }

        if (errors.Count > 0)
        {
            return new(QrOutcome.Invalid, Errors: errors);
        }

        var userId = tenant.UserId ?? throw new InvalidOperationException("Creating a QR code needs a user.");
        var hash = RequestHash(locationId, normalized!);

        // A retried request is answered from its key before anything new is reserved.
        if (await ReplayAsync(locationId, idempotencyKey!, userId, hash, ct).ConfigureAwait(false) is { } replay)
        {
            return replay;
        }

        await store.EnsureRouteAsync(locationId, route.TenantSlug, route.LocationSlug, clock.GetUtcNow(), ct).ConfigureAwait(false);
        for (var attempt = 1; attempt <= MaxReserveAttempts; attempt++)
        {
            var code = generator.NewCode();
            if (!QrCodes.IsWellFormed(code) || !await registry.TryReserveAsync(code, ct).ConfigureAwait(false))
            {
                continue; // issued before (or never valid): never used again
            }

            var now = clock.GetUtcNow();
            var created = new QrCode(code, locationId, normalized!, QrCodes.Active, 1, null, route.TenantSlug, route.LocationSlug, now, userId, null, null);
            switch (await store.CreateQrCodeAsync(created, idempotencyKey!, hash, now, ct).ConfigureAwait(false))
            {
                case QrCreateOutcome.Created:
                    await audit.RecordAsync(new AuditEntry("qr.created", "location", locationId.ToString(),
                        new Dictionary<string, string?> { ["name"] = normalized }), ct).ConfigureAwait(false);
                    return new(QrOutcome.Created, created);
                case QrCreateOutcome.Replayed or QrCreateOutcome.KeyReused:
                    // The same key was stored meanwhile (a parallel retry): its answer, not a second code.
                    return await ReplayAsync(locationId, idempotencyKey!, userId, hash, ct).ConfigureAwait(false) ?? new(QrOutcome.KeyReused);
                case QrCreateOutcome.CodeTaken:
                    continue;
            }
        }

        throw new InvalidOperationException($"No unused QR code after {MaxReserveAttempts} attempts.");
    }

    public async Task<QrResult> RevokeAsync(string code, CancellationToken ct)
    {
        if (await store.GetQrCodeAsync(code, ct).ConfigureAwait(false) is not { } existing)
        {
            return new(QrOutcome.NotFound);
        }

        if (!tenant.CanAccessLocation(existing.LocationId))
        {
            return new(QrOutcome.Forbidden);
        }

        if (!existing.IsActive)
        {
            return new(QrOutcome.Ok, existing); // permanent, and a retried revoke gets the same answer
        }

        var userId = tenant.UserId ?? throw new InvalidOperationException("Revoking a QR code needs a user.");
        if (await store.TryRevokeQrCodeAsync(code, userId, clock.GetUtcNow(), ct).ConfigureAwait(false))
        {
            await audit.RecordAsync(new AuditEntry("qr.revoked", "location", existing.LocationId.ToString(),
                new Dictionary<string, string?> { ["name"] = existing.Name }), ct).ConfigureAwait(false);
        }

        return new(QrOutcome.Ok, await store.GetQrCodeAsync(code, ct).ConfigureAwait(false));
    }

    /// <summary>The printable image of an active code: SVG or PNG, made on request, never stored (D6-20).</summary>
    public async Task<(QrResult Result, QrImage? Image)> ImageAsync(string code, string? format, int? size, CancellationToken ct)
    {
        if (await store.GetQrCodeAsync(code, ct).ConfigureAwait(false) is not { } existing)
        {
            return (new(QrOutcome.NotFound), null);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var kind = (format ?? "svg").ToUpperInvariant();
        if (kind is not ("SVG" or "PNG"))
        {
            errors["format"] = ["svg or png."];
        }

        var pixels = size ?? 1024;
        if (pixels is < MinImageSize or > MaxImageSize)
        {
            errors["size"] = [$"{MinImageSize}–{MaxImageSize} pixels."];
        }

        if (errors.Count > 0)
        {
            return (new(QrOutcome.Invalid, Errors: errors), null);
        }

        if (!existing.IsActive)
        {
            return (new(QrOutcome.Revoked, existing), null);
        }

        var url = QrCodes.Url(BaseUrl(), code);
        using var generatorQr = new QRCodeGenerator();
        using var data = generatorQr.CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
        var modules = data.ModuleMatrix.Count; // includes the 4-module quiet zone on each side
        var pixelsPerModule = Math.Max(1, pixels / modules);
        return kind == "PNG"
            ? (new(QrOutcome.Ok, existing), new QrImage(new PngByteQRCode(data).GetGraphic(pixelsPerModule), "image/png", $"qr-{code}.png"))
            : (new(QrOutcome.Ok, existing), new QrImage(
                Encoding.UTF8.GetBytes(new SvgQRCode(data).GetGraphic(pixelsPerModule)), "image/svg+xml", $"qr-{code}.svg"));
    }

    /// <summary>The address a code encodes.</summary>
    public string UrlOf(string code) => QrCodes.Url(BaseUrl(), code);

    private string BaseUrl() =>
        site.Value.BaseUrl is { Length: > 0 } url ? url : throw new InvalidOperationException("PublicSite:BaseUrl is not configured.");

    private async Task<QrResult?> ReplayAsync(Guid locationId, string key, Guid userId, string hash, CancellationToken ct)
    {
        var record = await store.GetQrIdempotencyAsync(locationId, key, ct).ConfigureAwait(false);
        if (record is null || record.ExpiresAt < clock.GetUtcNow())
        {
            return null;
        }

        if (record.UserId != userId || record.RequestHash != hash)
        {
            return new(QrOutcome.KeyReused);
        }

        return await store.GetQrCodeAsync(record.Code, ct).ConfigureAwait(false) is { } code
            ? new(QrOutcome.Existing, code)
            : throw new InvalidOperationException("Idempotency key refers to a missing QR code.");
    }

    private static string RequestHash(Guid locationId, string name) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"qr.create|{locationId:D}|{name}")));

    [GeneratedRegex(@"^[A-Za-z0-9_-]{8,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}
