namespace MenuX.Media.Application;

/// <summary>
/// Media settings (section <c>Media</c>). Defaults marked [A] are assumptions pending product-owner
/// confirmation; all are configuration, so changing them needs no code change.
/// </summary>
public sealed class MediaOptions
{
    public const string Section = "Media";

    /// <summary>[A] Maximum upload size (FR-MEDIA-03): 10 MB covers full-resolution phone photos.</summary>
    public long MaxUploadBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>[D] Formats SkiaSharp decodes reliably (library-licences.md); no HEIC in MVP-1.</summary>
    public IList<string> AllowedContentTypes { get; } = ["image/jpeg", "image/png", "image/webp"];

    /// <summary>[A] The two WebP rendition widths (doc 12: WebP only, two sizes): list thumbnail and detail view.</summary>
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
    /// FR-MEDIA-04 seam: storage limit in bytes per plan key (<c>tenants.plan_key</c>). Empty by default:
    /// no quota is defined until the SaaS plans are decided (U7), so every plan is unlimited.
    /// </summary>
    public IDictionary<string, long> StorageLimits { get; } = new Dictionary<string, long>(StringComparer.Ordinal);
}
