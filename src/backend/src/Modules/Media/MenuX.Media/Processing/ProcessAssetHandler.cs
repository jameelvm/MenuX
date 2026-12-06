using Amazon.DynamoDBv2.Model;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Tenancy;
using MenuX.Media.Application;
using MenuX.Media.Domain;
using MenuX.Media.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MenuX.Media.Processing;

/// <summary>Another worker holds a live lease on the asset; SQS redelivers the message later.</summary>
public sealed class MediaLeaseHeldException : Exception
{
    public MediaLeaseHeldException()
        : base("Another worker is processing this asset.")
    {
    }

    public MediaLeaseHeldException(string message)
        : base(message)
    {
    }

    public MediaLeaseHeldException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// <c>media.process_asset</c> handler (SQS <c>media</c> queue; ADR-18). Idempotent through conditional
/// state transitions: it acts only on a pending asset (or one whose lease expired), takes a lease, and
/// commits ready/rejected together with the usage change, guarded by the asset version. A duplicate or
/// late message finds the asset ready, rejected or deleted and does nothing. The lease only prevents two
/// workers from processing at once; it is not the job queue.
/// </summary>
public sealed partial class ProcessAssetHandler(
    MediaStore store, IAmazonS3 s3, IOptions<S3Options> s3Options, IOptions<MediaOptions> options, ITenantContext tenant,
    ILogger<ProcessAssetHandler> logger) : IMessageHandler
{
    public const string MissingSource = "missing_source";

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var assetId = message.Read<ProcessAssetMessage>().AssetId;
        var asset = await store.GetAsync(assetId, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        if (asset is null || asset.Status is not (MediaStatus.Pending or MediaStatus.Processing))
        {
            return; // deleted, already done, or not confirmed: nothing to do
        }

        if (asset.Status == MediaStatus.Processing && asset.LeaseUntil > now)
        {
            throw new MediaLeaseHeldException();
        }

        var owner = Guid.NewGuid().ToString("N");
        try
        {
            await store.ClaimAsync(asset, owner, now.AddSeconds(options.Value.LeaseSeconds), cancellationToken).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException e)
        {
            throw new MediaLeaseHeldException("The asset changed while claiming it.", e);
        }

        var claimed = await store.GetAsync(assetId, cancellationToken).ConfigureAwait(false);
        if (claimed?.LeaseOwner != owner)
        {
            throw new MediaLeaseHeldException();
        }

        try
        {
            await ProcessAsync(claimed, cancellationToken).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            // Our lease expired and another worker took over (or the asset was purged): its result counts.
            LogLeaseLost(logger, assetId);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            try
            {
                await store.ReleaseAsync(claimed, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ConditionalCheckFailedException)
            {
                // Lease already lost; nothing to release.
            }

            throw;
        }
    }

    private async Task ProcessAsync(MediaAsset claimed, CancellationToken ct)
    {
        var settings = options.Value;
        var bucket = s3Options.Value.BucketName(MediaTable.Bucket);
        var tenantId = tenant.TenantId!.Value;
        if (claimed.Attempts > settings.MaxProcessingAttempts)
        {
            await RejectAsync(claimed, RejectReasons.ProcessingFailed, bucket, ct).ConfigureAwait(false);
            return;
        }

        byte[] source;
        try
        {
            using var response = await s3.GetObjectAsync(bucket, claimed.SourceKey, ct).ConfigureAwait(false);
            if (response.ContentLength > settings.MaxUploadBytes)
            {
                await RejectAsync(claimed, RejectReasons.TooLarge, bucket, ct).ConfigureAwait(false);
                return;
            }

            using var buffer = new MemoryStream((int)Math.Max(0, response.ContentLength));
            await response.ResponseStream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            source = buffer.ToArray();
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            await RejectAsync(claimed, MissingSource, bucket, ct).ConfigureAwait(false);
            return;
        }

        var result = ImagePipeline.Process(source, claimed.ContentType, settings.MaxUploadBytes, settings.MaxPixels, [.. settings.RenditionWidths], settings.WebpQuality);
        if (result.RejectReason is { } reason)
        {
            await RejectAsync(claimed, reason, bucket, ct).ConfigureAwait(false);
            return;
        }

        var renditions = new List<Rendition>();
        foreach (var r in result.Renditions)
        {
            var key = MediaStore.RenditionKey(tenantId, claimed.Id, r.Width);
            using var body = new MemoryStream(r.Webp);
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucket,
                Key = key,
                InputStream = body,
                ContentType = "image/webp",
                Headers = { CacheControl = "public, max-age=31536000, immutable" },
            }, ct).ConfigureAwait(false);
            renditions.Add(new Rendition(r.Width, r.Height, key, r.Webp.LongLength));
        }

        var stored = claimed.SourceBytes + renditions.Sum(r => r.Bytes);
        await store.MarkReadyAsync(claimed, result.Width, result.Height, renditions, stored, ct).ConfigureAwait(false);
        LogReady(logger, claimed.Id, renditions.Count);
    }

    /// <summary>Deletes the source (it is never served or kept) and marks the asset rejected, releasing its pending bytes.</summary>
    private async Task RejectAsync(MediaAsset claimed, string reason, string bucket, CancellationToken ct)
    {
        foreach (var prefix in MediaStore.AssetPrefixes(tenant.TenantId!.Value, claimed.Id))
        {
            while (await S3PrefixPurge.PurgeOnceAsync(s3, bucket, prefix, cancellationToken: ct).ConfigureAwait(false) > 0)
            {
            }
        }

        await store.MarkRejectedAsync(claimed, reason, ct).ConfigureAwait(false);
        LogRejected(logger, claimed.Id, reason);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Media asset {AssetId} ready with {Count} rendition(s)")]
    private static partial void LogReady(ILogger logger, Guid assetId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Media asset {AssetId} rejected: {Reason}")]
    private static partial void LogRejected(ILogger logger, Guid assetId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Media asset {AssetId}: lease lost to another worker; leaving the result to it")]
    private static partial void LogLeaseLost(ILogger logger, Guid assetId);
}
