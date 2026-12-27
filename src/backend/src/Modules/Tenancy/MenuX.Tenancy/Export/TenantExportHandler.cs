using System.Globalization;
using System.IO.Compression;
using Amazon.S3;
using Amazon.S3.Transfer;
using MenuX.Infrastructure.Export;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Tenancy.Export;

/// <summary>
/// Prepares a business's export (D8-2; doc 07 §7.4): claims the row with a lease, lets every module write its part into
/// one ZIP file on disk, stores it in the exports bucket and marks the row <c>ready</c>. Idempotent: a duplicate task
/// finds nothing to claim. A failure is kept in the row and tried again by <see cref="TenantExportSweep"/>, not by SQS.
/// Any status except <c>deleting</c> and <c>deleted</c>: a suspended business can export too (D8-3).
/// </summary>
public sealed partial class TenantExportHandler(
    PlatformDataSource platform, IEnumerable<ITenantDataExport> modules, IAmazonS3 s3, IOptions<S3Options> s3Options,
    IOptions<TenantExportOptions> options, ILogger<TenantExportHandler> logger) : IMessageHandler
{
    private string Bucket => s3Options.Value.BucketName(TenantExportFiles.Bucket);

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var exportId = message.Read<TenantExportTask>().ExportId;
        var tenantId = message.TenantId ?? throw new InvalidOperationException($"Export task {message.MessageId} has no tenant.");
        var owner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
        if (await ClaimAsync(tenantId, exportId, owner, cancellationToken).ConfigureAwait(false) is not { } attempt)
        {
            LogNotClaimable(logger, exportId);
            return;
        }

        var key = TenantExportFiles.Key(tenantId, exportId, attempt);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(options.Value.TimeLimit);
            var size = await BuildAndStoreAsync(tenantId, key, limit.Token).ConfigureAwait(false);
            if (await FinishAsync(tenantId, exportId, owner, size, limit.Token).ConfigureAwait(false))
            {
                MenuXTelemetry.TenantExports.Add(1, new KeyValuePair<string, object?>(MenuXTelemetry.Keys.Outcome, "ready"));
                LogReady(logger, exportId, size);
            }
            else
            {
                // Erasing has started or the lease was lost: this file must not stay behind.
                await TenantExportSweep.DeleteFileAsync(s3, Bucket, key, cancellationToken).ConfigureAwait(false);
                LogObsolete(logger, exportId);
            }
        }
#pragma warning disable CA1031 // Every failure is stored in the row and retried from there.
        catch (Exception e) when (!cancellationToken.IsCancellationRequested) // the time limit is a failure; a shutdown isn't
#pragma warning restore CA1031
        {
            await FailAsync(tenantId, exportId, owner, e).ConfigureAwait(false);
        }
    }

    private async Task<int?> ClaimAsync(Guid tenantId, Guid exportId, string owner, CancellationToken ct)
    {
        await using var command = platform.DataSource.CreateCommand("""
            UPDATE tenancy.tenant_exports e
            SET status = 'running', attempts = e.attempts + 1, lease_owner = @owner, lease_until = now() + @lease, next_attempt_at = NULL, updated_at = now()
            FROM tenancy.tenants t
            WHERE e.tenant_id = @t AND e.id = @id AND t.id = e.tenant_id AND t.status NOT IN ('deleting', 'deleted')
              AND (e.status = 'pending' OR (e.status = 'running' AND e.lease_until < now()))
            RETURNING e.attempts
            """);
        Bind(command, tenantId, exportId, owner);
        command.Parameters.AddWithValue("lease", options.Value.LeaseDuration);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as int?;
    }

    private async Task<long> BuildAndStoreAsync(Guid tenantId, string key, CancellationToken ct)
    {
        // On disk, not in memory: the photos can be many gigabytes. The file is deleted when it is closed.
        var file = new FileStream(Path.Combine(Path.GetTempPath(), $"menux-export-{Guid.NewGuid():N}.zip"), new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
        });
        await using (file.ConfigureAwait(false))
        {
            var zip = await ZipArchive.CreateAsync(file, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct).ConfigureAwait(false);
            await using (zip.ConfigureAwait(false))
            {
                var archive = new TenantExportArchive(zip);
                foreach (var module in modules.OrderBy(m => m.ModuleKey, StringComparer.Ordinal))
                {
                    await module.ExportAsync(tenantId, archive, ct).ConfigureAwait(false);
                }

                await archive.AddTextAsync("README.txt", Readme(archive.Missing), ct).ConfigureAwait(false);
            }

            file.Position = 0;
            var size = file.Length;
            using var transfer = new TransferUtility(s3);
            await transfer.UploadAsync(new TransferUtilityUploadRequest
            {
                BucketName = Bucket,
                Key = key,
                InputStream = file,
                AutoCloseStream = false,
                ContentType = "application/zip",
            }, ct).ConfigureAwait(false);
            return size;
        }
    }

    /// <summary>
    /// Only while this run holds the lease and erasing hasn't started. The row lock on the business makes the start of
    /// erasing wait, so a file is either seen by the erase or not marked ready. Older files of the business end now.
    /// </summary>
    private async Task<bool> FinishAsync(Guid tenantId, Guid exportId, string owner, long size, CancellationToken ct)
    {
        var (connection, transaction) = await platform.BeginAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            await using (var allowed = new NpgsqlCommand(
                "SELECT status NOT IN ('deleting', 'deleted') FROM tenancy.tenants WHERE id = @t FOR SHARE", connection, transaction))
            {
                allowed.Parameters.AddWithValue("t", tenantId);
                if (await allowed.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
                {
                    return false;
                }
            }

            await using var finish = new NpgsqlCommand("""
                UPDATE tenancy.tenant_exports
                SET status = 'ready', completed_at = now(), expires_at = now() + @keep, size_bytes = @size,
                    lease_owner = NULL, lease_until = NULL, last_error = NULL, updated_at = now()
                WHERE tenant_id = @t AND id = @id AND status = 'running' AND lease_owner = @owner
                """, connection, transaction);
            Bind(finish, tenantId, exportId, owner);
            finish.Parameters.AddWithValue("keep", options.Value.FileLifetime);
            finish.Parameters.AddWithValue("size", size);
            if (await finish.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
            {
                return false;
            }

            await using var older = new NpgsqlCommand(
                "UPDATE tenancy.tenant_exports SET expires_at = now(), updated_at = now() WHERE tenant_id = @t AND id <> @id AND status = 'ready' AND expires_at > now()",
                connection, transaction);
            older.Parameters.AddWithValue("t", tenantId);
            older.Parameters.AddWithValue("id", exportId);
            await older.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }
    }

    private async Task FailAsync(Guid tenantId, Guid exportId, string owner, Exception error)
    {
        // Not cancellable: the failure must be stored before the message is acknowledged.
        await using var command = platform.DataSource.CreateCommand("""
            UPDATE tenancy.tenant_exports
            SET status = CASE WHEN attempts >= @max THEN 'failed' ELSE 'pending' END, next_attempt_at = now() + @retry,
                last_error = left(@error, 1000), lease_owner = NULL, lease_until = NULL, updated_at = now()
            WHERE tenant_id = @t AND id = @id AND lease_owner = @owner
            RETURNING status
            """);
        Bind(command, tenantId, exportId, owner);
        command.Parameters.AddWithValue("max", options.Value.MaxAttempts);
        command.Parameters.AddWithValue("retry", options.Value.RetryDelay);
        command.Parameters.AddWithValue("error", $"{error.GetType().Name}: {error.Message}");
        var status = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) as string;
        MenuXTelemetry.TenantExports.Add(1, new KeyValuePair<string, object?>(MenuXTelemetry.Keys.Outcome, status == "failed" ? "failed" : "retry"));
        if (status == "failed")
        {
            LogGivenUp(logger, error, exportId);
        }
        else
        {
            LogFailed(logger, error, exportId);
        }
    }

    private static void Bind(NpgsqlCommand command, Guid tenantId, Guid exportId, string owner)
    {
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("id", exportId);
        command.Parameters.AddWithValue("owner", owner);
    }

    private static string Readme(IReadOnlyList<string> missing) => $"""
        MenuX data export
        Created: {DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC

        tenancy.json      your business and its locations
        identity.json     your staff: names, email addresses and roles
        catalog.json      items, sizes, prices, allergens and modifier groups
        menus.json        menus, sections and the items placed in them (your current drafts)
        publishing.json   which menus are live, the published versions and the QR codes
        published-menus/  the content of every published version that is still kept
        media.json        the list of photos
        photos/           the original photos; items name their photo with imageAssetId

        Amounts are in the smallest unit of the currency: 1299 with USD is 12.99 dollars.
        This file contains personal data of your staff. Keep it in a safe place.

        {(missing.Count == 0 ? "All files are included." : "These files were no longer stored:\n" + string.Join('\n', missing))}

        """.ReplaceLineEndings("\r\n");

    [LoggerMessage(Level = LogLevel.Information, Message = "Export task {ExportId} not claimable (duplicate, finished or obsolete); acknowledged")]
    private static partial void LogNotClaimable(ILogger logger, Guid exportId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Export {ExportId} is ready ({Bytes} bytes)")]
    private static partial void LogReady(ILogger logger, Guid exportId, long bytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Export {ExportId} is no longer wanted (erasing started or lease lost); its file was removed")]
    private static partial void LogObsolete(ILogger logger, Guid exportId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Export {ExportId} failed; it is tried again")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid exportId);

    [LoggerMessage(Level = LogLevel.Error, Message = "ALARM: export {ExportId} failed too often and was given up; the owner has to ask again")]
    private static partial void LogGivenUp(ILogger logger, Exception exception, Guid exportId);
}
