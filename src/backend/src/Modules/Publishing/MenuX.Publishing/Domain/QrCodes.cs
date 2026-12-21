using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MenuX.Publishing.Domain;

/// <summary>Makes new QR code identifiers; replaceable in tests (collisions).</summary>
public interface IQrCodeGenerator
{
    string NewCode();
}

/// <summary>
/// ADR-11 (accepted 2026-12-21; doc 07 §3.3.1): 128 random bits from a cryptographically secure generator, base64url
/// without padding = 22 characters. Never derived from tenant, location or table IDs.
/// </summary>
public sealed class RandomQrCodeGenerator : IQrCodeGenerator
{
    public string NewCode() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(QrCodes.RandomBytes));
}

/// <summary>QR code rules (slice 6e, D6-20…D6-22).</summary>
public static partial class QrCodes
{
    public const int RandomBytes = 16;
    public const int Length = 22;
    public const int MaxNameLength = 40;

    public const string Active = "ACTIVE";
    public const string Revoked = "REVOKED";

    /// <summary>The format the edge function also checks: <c>^[A-Za-z0-9_-]{22}$</c>.</summary>
    public static bool IsWellFormed(string? code) => code is not null && CodePattern().IsMatch(code);

    /// <summary>
    /// SHA-256 of the code (D6-22): what the permanent registry stores. The code itself is never stored there; with 128
    /// random bits the hash can't be turned back into a code.
    /// </summary>
    public static byte[] Hash(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return SHA256.HashData(Encoding.ASCII.GetBytes(code));
    }

    /// <summary>The venue's short name for a code ("Table 4"): trimmed, 1–40 characters, no control characters. Null if invalid.</summary>
    public static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        return trimmed is { Length: > 0 and <= MaxNameLength } && !trimmed.Any(char.IsControl) ? trimmed : null;
    }

    /// <summary>The address encoded in the printed code: <c>{public site}/q/{code}</c>.</summary>
    public static string Url(string publicBaseUrl, string code)
    {
        ArgumentNullException.ThrowIfNull(publicBaseUrl);
        return $"{publicBaseUrl.TrimEnd('/')}/q/{code}";
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{22}\z", RegexOptions.CultureInvariant)] // \z, not $: $ also matches before a final line break
    private static partial Regex CodePattern();
}

/// <summary>A QR code item (doc 07 §3.3, <c>QR#{code}</c>). Slugs are copied in at creation; they can't change yet (D6-20).</summary>
public sealed record QrCode(
    string Code, Guid LocationId, string Name, string Status, long Revision, long? ProjectedRevision,
    string TenantSlug, string LocationSlug, DateTimeOffset CreatedAt, Guid CreatedBy, DateTimeOffset? RevokedAt, Guid? RevokedBy)
{
    public bool IsActive => Status == QrCodes.Active;
}

/// <summary>A location's public route item (doc 07 §3.3, <c>ROUTE#{tenantSlug}#{locationSlug}</c>).</summary>
public sealed record PublicRoute(Guid LocationId, string TenantSlug, string LocationSlug, long Revision);
