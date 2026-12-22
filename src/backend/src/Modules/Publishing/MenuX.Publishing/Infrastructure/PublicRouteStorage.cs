using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Storage;
using MenuX.Publishing.Domain;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Infrastructure;

/// <summary>
/// The public QR and route files (doc 04 §4.2, doc 06 §6; slice 6e): <c>data/qr/{code}.json</c> and
/// <c>data/routes/{tenantSlug}/{locationSlug}.json</c>, outside the tenant prefix because guests look them up by code or
/// slug. Routing data only (doc 09 §4.4); a revoked code's file is <c>{"status":"revoked"}</c> and nothing else.
/// Rebuildable projections of the <c>QR#</c>/<c>ROUTE#</c> items, never read to make decisions.
/// </summary>
public sealed class PublicRouteStorage(IAmazonS3 s3, IOptions<S3Options> options)
{
    public const string ContentType = "application/json";

    /// <summary>Doc 04 §4.1 cache table: QR and route files 300 s.</summary>
    public const string CacheControl = "public, max-age=300";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string BucketName => options.Value.BucketName(PublishingTable.PublicDataBucket);

    public static string QrKey(string code) => $"data/qr/{code}.json";

    public static string RouteKey(string tenantSlug, string locationSlug) => $"data/routes/{tenantSlug}/{locationSlug}.json";

    /// <summary>The file guests get for a code.</summary>
    public static byte[] QrContent(Guid tenantId, QrCode code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return code.IsActive
            ? JsonSerializer.SerializeToUtf8Bytes(new
            {
                status = "active",
                tenantId,
                locationId = code.LocationId,
                tenantSlug = code.TenantSlug,
                locationSlug = code.LocationSlug,
                manifest = ManifestStorage.Key(tenantId, code.LocationId),
            }, Json)
            : JsonSerializer.SerializeToUtf8Bytes(new { status = "revoked" }, Json);
    }

    /// <summary>The file a shared <c>/m/{tenantSlug}/{locationSlug}</c> link reads.</summary>
    public static byte[] RouteContent(Guid tenantId, PublicRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            tenantId,
            locationId = route.LocationId,
            tenantSlug = route.TenantSlug,
            locationSlug = route.LocationSlug,
            manifest = ManifestStorage.Key(tenantId, route.LocationId),
        }, Json);
    }

    public async Task PutAsync(string key, byte[] content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var body = new MemoryStream(content, writable: false);
        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = BucketName,
            Key = key,
            InputStream = body,
            ContentType = ContentType,
            Headers = { CacheControl = CacheControl },
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Removes every version of the file (tenant purge, or a write that landed after it). Returns the versions deleted.</summary>
    public Task<int> RemoveOnceAsync(string key, CancellationToken ct) =>
        S3PrefixPurge.PurgeKeyOnceAsync(s3, BucketName, key, cancellationToken: ct);

    public async Task RemoveAsync(string key, CancellationToken ct)
    {
        while (await RemoveOnceAsync(key, ct).ConfigureAwait(false) > 0)
        {
        }
    }
}
