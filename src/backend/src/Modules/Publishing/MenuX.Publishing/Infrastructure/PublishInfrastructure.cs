using Amazon.DynamoDBv2;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Storage;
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

/// <summary>Content-addressed snapshot files in the public data bucket (doc 06 §6.1; D5-18).</summary>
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
