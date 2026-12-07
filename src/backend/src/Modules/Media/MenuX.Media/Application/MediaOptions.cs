namespace MenuX.Media.Application;

/// <summary>
/// Media settings (section <c>Media</c>). Upload policy decided by the product owner 2026-12-06 (doc 13
/// §1f D3-8); all values are configuration, so changing them needs no code change.
/// </summary>
public sealed class MediaOptions
{
    public const string Section = "Media";

    /// <summary>Maximum size per original upload (FR-MEDIA-03): 10 MB (decided 2026-12-06).</summary>
    public long MaxUploadBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>JPEG, PNG and WebP (decided 2026-12-06); no HEIC in MVP-1.</summary>
    public IList<string> AllowedContentTypes { get; } = ["image/jpeg", "image/png", "image/webp"];

    /// <summary>The two approved WebP rendition widths, never upscaled (decided 2026-12-06): list thumbnail and detail view.</summary>
    public IList<int> RenditionWidths { get; } = [400, 1200];

    /// <summary>[D] WebP quality.</summary>
    public int WebpQuality { get; set; } = 80;

    /// <summary>[D] Decompression-bomb guard: maximum source pixels.</summary>
    public long MaxPixels { get; set; } = 40_000_000;

    /// <summary>Lifetime of a presigned upload URL.</summary>
    public int UploadUrlMinutes { get; set; } = 15;

    /// <summary>Processing lease; longer than one processing run, so a crashed worker's asset is reclaimed.</summary>
    public int LeaseSeconds { get; set; } = 120;

    /// <summary>[D] Processing attempts before an asset is rejected as <c>processing_failed</c> (below the SQS DLQ threshold of 5).</summary>
    public int MaxProcessingAttempts { get; set; } = 3;

    /// <summary>Reconciliation removes unreferenced objects only when older than this (in-flight uploads and renditions are younger).</summary>
    public int OrphanGraceHours { get; set; } = 48;

    /// <summary>Base URL for rendition links (LocalStack bucket URL locally; CloudFront <c>/media</c> later).</summary>
    public string PublicBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Local development only: when set, replaces the scheme and host of presigned upload URLs, e.g.
    /// <c>/s3</c> on the admin dev server, which proxies to LocalStack and restores the signed <c>Host</c>
    /// header (the HTTPS admin page can't send to LocalStack's plain-HTTP port). Empty in AWS: the browser
    /// uploads to S3 directly under the bucket CORS rule (doc 09 §5).
    /// </summary>
    public string UploadBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// FR-MEDIA-04 seam: storage limit in bytes per plan key (<c>tenants.plan_key</c>). Empty by default:
    /// no quota is defined until the SaaS plans are decided (U7), so every plan is unlimited.
    /// </summary>
    public IDictionary<string, long> StorageLimits { get; } = new Dictionary<string, long>(StringComparer.Ordinal);
}
