using Amazon.S3;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Reconciliation;
using MenuX.Infrastructure.Storage;
using MenuX.Tenancy.Deletion;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Tenancy.Export;

/// <summary>
/// Every few minutes (D6-15): deletes the files of exports that ended (after 7 days, replaced by a newer one, or given
/// up), and sends the task again for exports that are due (failed run, lost message, crashed worker). Returns only the
/// tasks sent again: deleting old files is routine, not a repair.
/// </summary>
public sealed class TenantExportSweep(
    PlatformDataSource platform, IAmazonS3 s3, IOptions<S3Options> s3Options, IOptions<TenantExportOptions> options) : IReconcilerSweep
{
    private const int BatchSize = 100;

    public string Name => "tenant_exports";

    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        await GiveUpAsync(cancellationToken).ConfigureAwait(false);
        await DeleteEndedFilesAsync(cancellationToken).ConfigureAwait(false);
        return await RequeueAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes every version of one stored file, or of everything under a prefix that ends with '/'.</summary>
    internal static async Task DeleteFileAsync(IAmazonS3 s3, string bucket, string keyOrPrefix, CancellationToken ct)
    {
        int deleted;
        do
        {
            deleted = keyOrPrefix.EndsWith('/')
                ? await S3PrefixPurge.PurgeOnceAsync(s3, bucket, keyOrPrefix, cancellationToken: ct).ConfigureAwait(false)
                : await S3PrefixPurge.PurgeKeyOnceAsync(s3, bucket, keyOrPrefix, cancellationToken: ct).ConfigureAwait(false);
        }
        while (deleted > 0);
    }

    /// <summary>A worker that crashes on every run never stores a failure itself.</summary>
    private async Task GiveUpAsync(CancellationToken ct)
    {
        await using var command = platform.DataSource.CreateCommand("""
            UPDATE tenancy.tenant_exports SET status = 'failed', lease_owner = NULL, lease_until = NULL, next_attempt_at = now(), updated_at = now(),
                last_error = coalesce(last_error, 'The worker stopped during every run.')
            WHERE status = 'running' AND lease_until < now() AND attempts >= @max
            """);
        command.Parameters.AddWithValue("max", options.Value.MaxAttempts);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task DeleteEndedFilesAsync(CancellationToken ct)
    {
        // A failed export has an end only while its files may still exist; both are cleared together below.
        var ended = new List<(Guid TenantId, Guid Id)>();
        await using (var select = platform.DataSource.CreateCommand("""
            SELECT tenant_id, id FROM tenancy.tenant_exports
            WHERE (status = 'ready' AND expires_at <= now()) OR (status = 'failed' AND next_attempt_at IS NOT NULL)
            LIMIT @batch
            """))
        {
            select.Parameters.AddWithValue("batch", BatchSize);
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ended.Add((reader.GetGuid(0), reader.GetGuid(1)));
            }
        }

        foreach (var (tenantId, id) in ended)
        {
            // The files first: if this stops in between, the row still says there is something to delete.
            await DeleteFileAsync(s3, s3Options.Value.BucketName(TenantExportFiles.Bucket), TenantExportFiles.ExportPrefix(tenantId, id), ct).ConfigureAwait(false);
            await using var done = platform.DataSource.CreateCommand("""
                UPDATE tenancy.tenant_exports SET status = CASE status WHEN 'ready' THEN 'expired' ELSE status END, next_attempt_at = NULL, updated_at = now()
                WHERE tenant_id = @t AND id = @id AND status IN ('ready', 'failed')
                """);
            done.Parameters.AddWithValue("t", tenantId);
            done.Parameters.AddWithValue("id", id);
            await done.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<int> RequeueAsync(CancellationToken ct)
    {
        var (connection, transaction) = await platform.BeginAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            var due = new List<(Guid TenantId, Guid Id)>();
            await using (var command = new NpgsqlCommand("""
                UPDATE tenancy.tenant_exports SET status = 'pending', next_attempt_at = now() + @again, lease_owner = NULL, lease_until = NULL, updated_at = now()
                WHERE (status = 'pending' AND next_attempt_at <= now()) OR (status = 'running' AND lease_until < now())
                RETURNING tenant_id, id
                """, connection, transaction))
            {
                command.Parameters.AddWithValue("again", options.Value.RequeueAfter);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    due.Add((reader.GetGuid(0), reader.GetGuid(1)));
                }
            }

            foreach (var (tenantId, id) in due)
            {
                await OutboxWriter.WriteAsync(connection, transaction, TenancyOutbox.Schema,
                    new OutboundMessage(QueueNames.Tenancy, TenantExportFiles.MessageType, tenantId, new TenantExportTask(id)), ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return due.Count;
        }
    }
}
