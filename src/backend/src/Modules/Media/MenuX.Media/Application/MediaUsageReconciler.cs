using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Tenancy;
using MenuX.Media.Domain;
using MenuX.Media.Infrastructure;
using Microsoft.Extensions.Options;

namespace MenuX.Media.Application;

/// <summary>
/// The result of one reconciliation. <see cref="Recorded"/> is the usage item; <see cref="Computed"/> is
/// recomputed from the asset items; object figures come from S3 (all versions under the tenant prefix).
/// </summary>
public sealed record UsageReconciliationReport(
    StorageUsage Recorded,
    StorageUsage Computed,
    long ObjectBytes,
    long ExpectedObjectBytes,
    IReadOnlyList<string> OrphanObjects,
    IReadOnlyList<string> MissingObjects,
    bool Repaired,
    int OrphanVersionsDeleted)
{
    public bool CountersMatch => Recorded == Computed;

    public bool Consistent => CountersMatch && OrphanObjects.Count == 0 && MissingObjects.Count == 0 && ObjectBytes == ExpectedObjectBytes;
}

/// <summary>
/// Usage reconciliation (FR-MEDIA-04): detects drift between the recorded counters, the asset items and
/// the objects actually in S3 — e.g. files left behind when a delete failed halfway, or a counter bug.
/// With <c>repair</c> it rewrites the counters from the asset items (only if no counter change happened
/// while it ran) and deletes unreferenced objects older than the grace period. Runs per tenant.
/// </summary>
public sealed class MediaUsageReconciler(
    MediaStore store, IAmazonS3 s3, IOptions<S3Options> s3Options, IOptions<MediaOptions> options, ITenantContext tenant)
{
    public async Task<UsageReconciliationReport> ReconcileAsync(bool repair, CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("Reconciliation needs a tenant context.");
        var bucket = s3Options.Value.BucketName(MediaTable.Bucket);

        // Usage first: any counter change after this read bumps the revision and voids the repair.
        var (recorded, revision) = await store.GetUsageAsync(ct).ConfigureAwait(false);
        var assets = await store.ListAllAsync(ct).ConfigureAwait(false);
        var versions = await ListVersionsAsync(bucket, MediaStore.TenantPrefix(tenantId), ct).ConfigureAwait(false);

        var ready = assets.Where(a => a.Status == MediaStatus.Ready).ToList();
        var inFlight = assets.Where(a => a.Status is MediaStatus.Pending or MediaStatus.Processing).ToList();
        var computed = new StorageUsage(ready.Sum(a => a.StoredBytes), inFlight.Sum(a => a.SourceBytes), ready.Count);

        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in inFlight)
        {
            expected.Add(a.SourceKey);
        }

        foreach (var a in ready)
        {
            expected.Add(a.SourceKey);
            expected.UnionWith(a.Renditions.Select(r => r.Key));
        }

        // A source uploaded but not yet confirmed is neither expected nor an orphan.
        var tolerated = assets.Where(a => a.Status == MediaStatus.AwaitingUpload).Select(a => a.SourceKey).ToHashSet(StringComparer.Ordinal);
        var live = versions.Where(v => v.IsLatest == true && v.IsDeleteMarker != true).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        var objectBytes = versions.Where(v => v.IsDeleteMarker != true && !tolerated.Contains(v.Key)).Sum(v => v.Size ?? 0);
        var orphans = versions.Select(v => v.Key).Distinct(StringComparer.Ordinal)
            .Where(k => !expected.Contains(k) && !tolerated.Contains(k)).Order(StringComparer.Ordinal).ToList();
        var missing = expected.Where(k => !live.Contains(k)).Order(StringComparer.Ordinal).ToList();

        var repaired = false;
        var deleted = 0;
        if (repair)
        {
            if (recorded != computed)
            {
                repaired = await store.RepairUsageAsync(computed, revision, ct).ConfigureAwait(false);
            }

            var cutoff = DateTime.UtcNow.AddHours(-options.Value.OrphanGraceHours);
            var stale = versions
                .Where(v => orphans.Contains(v.Key, StringComparer.Ordinal) && v.LastModified is { } m && m.ToUniversalTime() < cutoff)
                .Select(v => new KeyVersion { Key = v.Key, VersionId = v.VersionId }).ToList();
            foreach (var chunk in stale.Chunk(1000))
            {
                await s3.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = bucket, Objects = [.. chunk], Quiet = true }, ct).ConfigureAwait(false);
                deleted += chunk.Length;
            }
        }

        return new UsageReconciliationReport(recorded, computed, objectBytes, computed.TotalBytes, orphans, missing, repaired, deleted);
    }

    private async Task<List<S3ObjectVersion>> ListVersionsAsync(string bucket, string prefix, CancellationToken ct)
    {
        var all = new List<S3ObjectVersion>();
        var request = new ListVersionsRequest { BucketName = bucket, Prefix = prefix };
        while (true)
        {
            var page = await s3.ListVersionsAsync(request, ct).ConfigureAwait(false);
            all.AddRange(page.Versions ?? []);
            if (page.IsTruncated != true)
            {
                return all;
            }

            request.KeyMarker = page.NextKeyMarker;
            request.VersionIdMarker = page.NextVersionIdMarker;
        }
    }
}
