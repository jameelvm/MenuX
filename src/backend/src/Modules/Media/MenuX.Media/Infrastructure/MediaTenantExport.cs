using System.Net;
using Amazon.S3;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Export;
using MenuX.Infrastructure.Storage;
using MenuX.Media.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MenuX.Media.Infrastructure;

/// <summary>
/// Media's part of a business's export (D8-2): <c>media.json</c> and every original photo, unchanged, as
/// <c>photos/{assetId}.{jpg|png|webp}</c>. The smaller versions MenuX makes for the menu aren't included.
/// </summary>
internal sealed class MediaTenantExport(IAmazonS3 s3, IOptions<S3Options> s3Options, IServiceScopeFactory scopes) : ITenantDataExport
{
    private static readonly DynamoExportMap Map = new(new Dictionary<string, string> { ["MEDIA"] = "photos" }, ["STORAGE_USAGE", "OUTBOX"])
    {
        HiddenAttributes = ["sourceKey", "renditions", "uploadExpiresAt", "attempts", "leaseOwner", "leaseUntil"],
    };

    public string ModuleKey => MediaTenantPurge.Key;

    public async Task ExportAsync(Guid tenantId, TenantExportArchive archive, CancellationToken cancellationToken)
    {
        var photos = await DynamoTenantExport.WriteTableAsync(scopes, ModuleKey, MediaTable.Name, Map, tenantId, archive, cancellationToken).ConfigureAwait(false);
        foreach (var photo in photos.Where(p => DynamoTenantExport.Entity(p) == "MEDIA" && p["status"].S == MediaStatus.Ready))
        {
            var extension = photo["contentType"].S switch { "image/png" => "png", "image/webp" => "webp", _ => "jpg" };
            var path = $"photos/{photo["assetId"].S}.{extension}";
            try
            {
                using var stored = await s3.GetObjectAsync(s3Options.Value.BucketName(MediaTable.Bucket), photo["sourceKey"].S, cancellationToken).ConfigureAwait(false);
                await archive.AddFileAsync(path, stored.ResponseStream, compress: false, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                archive.ReportMissing(path); // e.g. deleted while the export runs
            }
        }
    }
}
