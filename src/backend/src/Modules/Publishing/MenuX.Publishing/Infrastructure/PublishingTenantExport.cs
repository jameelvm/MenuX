using System.Net;
using Amazon.S3;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Export;
using MenuX.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MenuX.Publishing.Infrastructure;

/// <summary>
/// Publishing's part of a business's export (D8-2): <c>publishing.json</c> (what is live, the published versions, the QR
/// codes) and the content of every kept version as <c>published-menus/{menuId}/{publishNumber}.json</c>.
/// </summary>
internal sealed class PublishingTenantExport(IAmazonS3 s3, IOptions<S3Options> s3Options, IServiceScopeFactory scopes) : ITenantDataExport
{
    private static readonly DynamoExportMap Map = new(
        new Dictionary<string, string> { ["CURRENT"] = "liveMenus", ["VER"] = "publishedVersions", [PublishingStore.QrPrefix] = "qrCodes" },
        ["PUB", "MANIFEST", PublishingStore.RoutePrefix, "JOB", "ACTIVEJOB", "ARCHIVEGUARD", "IDEMP", "QRIDEMP", "OUTBOX"])
    {
        HiddenAttributes = ["snapshotKey", "sourceChangeSeq", "pointerRevision", "jobId", "revision", "projectedRevision", "snapshotRemovedAt"],
        AddFromKey = item =>
        {
            if (DynamoTenantExport.Entity(item) == PublishingStore.QrPrefix)
            {
                item["code"] = new(item[DynamoKeys.Pk].S[(PublishingStore.QrPrefix.Length + 1)..]);
            }
            else
            {
                DynamoExportMap.AddMenuId(item);
            }
        },
    };

    public string ModuleKey => PublishingModule.PurgeModuleKey;

    public async Task ExportAsync(Guid tenantId, TenantExportArchive archive, CancellationToken cancellationToken)
    {
        var items = await DynamoTenantExport.WriteTableAsync(scopes, ModuleKey, PublishingTable.Name, Map, tenantId, archive, cancellationToken).ConfigureAwait(false);
        foreach (var version in items.Where(i => DynamoTenantExport.Entity(i) == "VER"))
        {
            var path = $"published-menus/{version["menuId"].S}/{version["publishNumber"].N}.json";
            try
            {
                using var stored = await s3.GetObjectAsync(
                    s3Options.Value.BucketName(PublishingTable.PublicDataBucket), version["snapshotKey"].S, cancellationToken).ConfigureAwait(false);
                await archive.AddFileAsync(path, stored.ResponseStream, compress: true, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                if (!version.ContainsKey("snapshotRemovedAt")) // cleaned up on purpose (D5-5)
                {
                    archive.ReportMissing(path);
                }
            }
        }
    }
}
