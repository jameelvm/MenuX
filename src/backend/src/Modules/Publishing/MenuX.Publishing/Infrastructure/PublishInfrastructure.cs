using Amazon.DynamoDBv2;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Storage;
using MenuX.Publishing.Domain;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Infrastructure;

/// <summary>
/// The DynamoDB client of the publish commit (doc 04 §4.1; D5-13): the commit runs while the tenant status row is
/// locked (hold limit 15 s), so its call is bounded — 4 s per attempt, at most one retry (≤ 10 s with back-off).
/// Tests may register their own instance (fault injection).
/// </summary>
public sealed class PublishCommitDynamo(IAmazonDynamoDB client) : IDisposable
{
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(4);

    public const int MaxRetries = 1;

    public IAmazonDynamoDB Client { get; } = client;

    public static PublishCommitDynamo Create(DynamoOptions options) => new(DynamoClientFactory.Create(options, config =>
    {
        config.Timeout = AttemptTimeout;
        config.MaxErrorRetry = MaxRetries;
    }));

    public void Dispose() => Client.Dispose();
}

/// <summary>Outcome of <see cref="SnapshotStorage.RestoreAsync"/>.</summary>
public enum SnapshotRestore
{
    /// <summary>The snapshot exists; nothing was done.</summary>
    Present,

    /// <summary>An earlier version with the recorded checksum was copied back.</summary>
    Restored,

    /// <summary>No earlier version matches: the content is lost (republish the menu).</summary>
    NoMatchingVersion,
}

/// <summary>
/// Content-addressed snapshot files in the public data bucket (doc 06 §6.1; D5-18). Stored content, not a
/// rebuildable projection (D6-16): protected by bucket versioning, checked by the reconciler.
/// </summary>
public sealed class SnapshotStorage(IAmazonS3 s3, IOptions<S3Options> options)
{
    public const string ContentType = "application/json";

    /// <summary>Immutable: a snapshot's name is its hash, so it is cached for a year.</summary>
    public const string CacheControl = "public, max-age=31536000, immutable";

    public static string Key(Guid tenantId, string hash) => $"data/t/{tenantId:D}/snapshots/{hash}.json";

    public static string TenantPrefix(Guid tenantId) => $"data/t/{tenantId:D}/";

    public string BucketName => options.Value.BucketName(PublishingTable.PublicDataBucket);

    /// <summary>
    /// <c>PutObject</c> with <c>If-None-Match: *</c>: the same draft gives the same hash and bytes, so an existing
    /// object (<c>412</c>) already holds this content and counts as stored. Returns the key.
    /// </summary>
    public async Task<string> PutAsync(Guid tenantId, string hash, byte[] content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var key = Key(tenantId, hash);
        try
        {
            using var body = new MemoryStream(content, writable: false);
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = BucketName,
                Key = key,
                InputStream = body,
                ContentType = ContentType,
                IfNoneMatch = "*",
                Headers = { CacheControl = CacheControl },
            }, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.PreconditionFailed)
        {
            // Already stored by an earlier attempt or an identical draft.
        }

        return key;
    }

    /// <summary>Whether the snapshot's current version exists (the reconciler's check, D6-16).</summary>
    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        try
        {
            await s3.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = BucketName, Key = key }, ct).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound && e.ErrorCode != "NoSuchBucket")
        {
            return false;
        }
    }

    /// <summary>Whether the bucket keeps old versions: what makes a deleted snapshot recoverable (D6-16).</summary>
    public async Task<bool> IsVersioningEnabledAsync(CancellationToken ct) =>
        (await s3.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = BucketName }, ct).ConfigureAwait(false))
            .VersioningConfig?.Status == VersionStatus.Enabled;

    /// <summary>
    /// Restores a missing snapshot from an earlier S3 version whose bytes match <paramref name="checksum"/> (newest
    /// first), by writing those bytes back. Never builds content: a snapshot can't be recreated from the
    /// database (D6-16). Safe to repeat: a present snapshot is left alone.
    /// </summary>
    public async Task<SnapshotRestore> RestoreAsync(string key, string checksum, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (await ExistsAsync(key, ct).ConfigureAwait(false))
        {
            return SnapshotRestore.Present;
        }

        var versions = new List<S3ObjectVersion>();
        ListVersionsResponse page;
        var request = new ListVersionsRequest { BucketName = BucketName, Prefix = key };
        do
        {
            page = await s3.ListVersionsAsync(request, ct).ConfigureAwait(false);
            versions.AddRange((page.Versions ?? []).Where(v => v.Key == key && v.IsDeleteMarker != true));
            (request.KeyMarker, request.VersionIdMarker) = (page.NextKeyMarker, page.NextVersionIdMarker);
        }
        while (page.IsTruncated == true);

        foreach (var version in versions.OrderByDescending(v => v.LastModified))
        {
            byte[] content;
            using (var response = await s3.GetObjectAsync(
                new GetObjectRequest { BucketName = BucketName, Key = key, VersionId = version.VersionId }, ct).ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                await response.ResponseStream.CopyToAsync(buffer, ct).ConfigureAwait(false);
                content = buffer.ToArray();
            }

            if (!StoredSnapshot.Matches(content, checksum))
            {
                continue; // not this content: never restore something else under the snapshot's name
            }

            // The verified bytes of that version, written back only while the snapshot is still absent (S3 refuses a
            // copy onto the same key without other changes, and a concurrent restore must not be overwritten).
            try
            {
                using var body = new MemoryStream(content, writable: false);
                await s3.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = BucketName,
                    Key = key,
                    InputStream = body,
                    ContentType = ContentType,
                    IfNoneMatch = "*",
                    Headers = { CacheControl = CacheControl },
                }, ct).ConfigureAwait(false);
                return SnapshotRestore.Restored;
            }
            catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.PreconditionFailed)
            {
                return SnapshotRestore.Present; // restored meanwhile
            }
        }

        return SnapshotRestore.NoMatchingVersion;
    }

    /// <summary>
    /// Removes a cleaned-up version's file (D5-5). The bucket keeps the bytes as an old S3 version until its lifecycle rule
    /// removes them (pending AWS). Removing it again is harmless.
    /// </summary>
    public Task DeleteAsync(string key, CancellationToken ct) =>
        s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = BucketName, Key = key }, ct);

    /// <summary>A stored snapshot's bytes; null if the object doesn't exist (cleaned up, D5-5).</summary>
    public async Task<byte[]?> GetAsync(string key, CancellationToken ct)
    {
        try
        {
            using var response = await s3.GetObjectAsync(new GetObjectRequest { BucketName = BucketName, Key = key }, ct).ConfigureAwait(false);
            using var content = new MemoryStream();
            await response.ResponseStream.CopyToAsync(content, ct).ConfigureAwait(false);
            return content.ToArray();
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
