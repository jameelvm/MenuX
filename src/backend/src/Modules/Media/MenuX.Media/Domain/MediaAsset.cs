namespace MenuX.Media.Domain;

/// <summary>Asset lifecycle (doc 07 §3.5 MD2–MD4).</summary>
public static class MediaStatus
{
    /// <summary>Upload URL issued; the file isn't confirmed yet.</summary>
    public const string AwaitingUpload = "awaiting_upload";

    /// <summary>Upload confirmed; processing message enqueued (outbox → SQS <c>media</c>).</summary>
    public const string Pending = "pending";

    /// <summary>A worker holds the lease.</summary>
    public const string Processing = "processing";

    /// <summary>Renditions written; usable.</summary>
    public const string Ready = "ready";

    /// <summary>Failed validation (type, magic bytes, dimensions); the source was deleted.</summary>
    public const string Rejected = "rejected";

    public static bool IsValid(string? status) => status is AwaitingUpload or Pending or Processing or Ready or Rejected;
}

/// <summary>One WebP rendition under <c>t/{tenantId}/processed/{assetId}/{width}.webp</c>.</summary>
public sealed record Rendition(int Width, int Height, string Key, long Bytes);

/// <summary>
/// A media asset (doc 07 §3.5). <see cref="StoredBytes"/> is what the asset counts against the tenant's
/// storage usage once ready: source + renditions (FR-MEDIA-04).
/// </summary>
public sealed record MediaAsset
{
    public required Guid Id { get; init; }

    public required string Status { get; init; }

    public required string ContentType { get; init; }

    /// <summary>Size the client declared when it asked for the upload URL.</summary>
    public required long DeclaredBytes { get; init; }

    /// <summary>Actual size of the uploaded source, known from <c>complete</c> on.</summary>
    public long SourceBytes { get; init; }

    public long StoredBytes { get; init; }

    public required string SourceKey { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public IReadOnlyList<Rendition> Renditions { get; init; } = [];

    public string? RejectReason { get; init; }

    public required DateTimeOffset UploadExpiresAt { get; init; }

    public string? LeaseOwner { get; init; }

    public DateTimeOffset? LeaseUntil { get; init; }

    public int Attempts { get; init; }

    public long Version { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public Guid? CreatedBy { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// The tenant's storage usage counters (item <c>USAGE</c>, F5 counter upsert). Committed bytes come from
/// ready assets; pending bytes from confirmed uploads not yet processed.
/// </summary>
public sealed record StorageUsage(long StoredBytes, long PendingBytes, long AssetCount)
{
    public static StorageUsage Empty { get; } = new(0, 0, 0);

    public long TotalBytes => StoredBytes + PendingBytes;
}
