using Amazon.S3;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Storage;
using MenuX.Tenancy.Export;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Tenancy.Deletion;

/// <summary>
/// Tenancy purge: the export files (every object version), then the export rows and the locations (later also settings and feature flags). The tenant row itself
/// stays, set to <c>deleted</c> by the supervisor when every module is done. Platform role, no outbox writes.
/// </summary>
internal sealed class TenancyTenantPurge(PlatformDataSource platform, IAmazonS3 s3, IOptions<S3Options> s3Options) : ITenantDataPurge
{
    public string ModuleKey => "tenancy";

    public async Task<long> PurgeAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var files = await S3PrefixPurge.PurgeOnceAsync(
            s3, s3Options.Value.BucketName(TenantExportFiles.Bucket), TenantExportFiles.TenantPrefix(tenantId), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (files > 0)
        {
            return files;
        }

        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            await using var command = new NpgsqlCommand(
                "DELETE FROM tenancy.tenant_exports WHERE tenant_id = @t; DELETE FROM tenancy.locations WHERE tenant_id = @t", connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return deleted;
        }
    }
}
