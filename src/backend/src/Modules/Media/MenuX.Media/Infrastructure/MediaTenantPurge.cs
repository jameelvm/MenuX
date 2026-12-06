using Amazon.S3;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MenuX.Media.Infrastructure;

/// <summary>
/// Tenant purge for Media (doc 07 §7.3): first every object version under <c>t/{tenantId}/</c> in the
/// media bucket (TI-11), then the table items through TenantIndex. Each call deletes one batch; the
/// purge task calls again until it returns 0.
/// </summary>
internal sealed class MediaTenantPurge(IAmazonS3 s3, IOptions<S3Options> s3Options, IServiceScopeFactory scopes) : ITenantDataPurge
{
    public const string Key = "media";

    public string ModuleKey => Key;

    public async Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var objects = await S3PrefixPurge.PurgeOnceAsync(
            s3, s3Options.Value.BucketName(MediaTable.Bucket), MediaStore.TenantPrefix(tenantId), cancellationToken: cancellationToken).ConfigureAwait(false);
        return objects > 0
            ? objects
            : await DynamoTenantPurge.PurgeTableOnceAsync(scopes, MediaTable.Name, tenantId, cancellationToken).ConfigureAwait(false);
    }
}
