using System.Globalization;
using Amazon.SQS;
using Amazon.SQS.Model;
using MenuX.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Infrastructure.Messaging;

/// <summary>SQS message attribute names set by the relay.</summary>
public static class MessageAttributes
{
    /// <summary>Message type, e.g. <c>tenancy.purge_module</c>.</summary>
    public const string Type = "type";

    /// <summary>The outbox record ID: de-duplication key (inbox) and correlation ID (doc 06 §5.1).</summary>
    public const string MessageId = "messageId";

    /// <summary>The tenant the message belongs to (absent for platform-level messages).</summary>
    public const string TenantId = "tenantId";
}

/// <summary>
/// Outbox relay (ADR-18 §3): reads unsent outbox rows, sends them to SQS with <c>SendMessageBatch</c>,
/// then marks them sent, as the platform role. Rows are locked with <c>FOR UPDATE SKIP LOCKED</c>, so
/// several relay instances don't send the same row concurrently. A crash after sending but before the
/// commit sends the row again on the next pass: delivery is at least once and handlers are idempotent.
/// </summary>
public sealed partial class OutboxRelay(
    PlatformDataSource platform, IAmazonSQS sqs, SqsQueueDirectory queues, OutboxSchemas schemas, ILogger<OutboxRelay> logger)
{
    private const int RowsPerPass = 100;
    private const int SqsBatchSize = 10;

    /// <summary>One pass over every registered outbox; returns the number of messages sent.</summary>
    public async Task<int> RelayOnceAsync(CancellationToken cancellationToken = default)
    {
        var sent = 0;
        foreach (var schema in schemas.All)
        {
            sent += await RelaySchemaAsync(schema, cancellationToken).ConfigureAwait(false);
        }

        return sent;
    }

    private async Task<int> RelaySchemaAsync(string schema, CancellationToken cancellationToken)
    {
        var (connection, transaction) = await platform.BeginAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            var rows = await ReadUnsentAsync(connection, transaction, schema, cancellationToken).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return 0;
            }

            var sentIds = new List<Guid>();
            var failedIds = new List<Guid>();
            foreach (var group in rows.GroupBy(r => r.Queue, StringComparer.Ordinal))
            {
                var url = await queues.GetUrlAsync(group.Key, cancellationToken).ConfigureAwait(false);
                foreach (var chunk in group.Chunk(SqsBatchSize))
                {
                    var response = await sqs.SendMessageBatchAsync(new SendMessageBatchRequest
                    {
                        QueueUrl = url,
                        Entries = [.. chunk.Select(ToEntry)],
                    }, cancellationToken).ConfigureAwait(false);

                    sentIds.AddRange((response.Successful ?? []).Select(s => Guid.ParseExact(s.Id, "N")));
                    foreach (var failure in response.Failed ?? [])
                    {
                        failedIds.Add(Guid.ParseExact(failure.Id, "N"));
                        LogSendFailed(logger, schema, failure.Id, failure.Code, failure.Message);
                    }
                }
            }

            await MarkAsync(connection, transaction, schema, "published_at = now()", sentIds, cancellationToken).ConfigureAwait(false);
            await MarkAsync(connection, transaction, schema, "attempts = attempts + 1", failedIds, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return sentIds.Count;
        }
    }

    private static async Task<List<OutboxRow>> ReadUnsentAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // Schema names come from OutboxSchemas (validated identifiers).
        await using var command = new NpgsqlCommand(
            $"""
            SELECT id, queue, type, tenant_id, payload::text FROM {schema}.outbox
            WHERE published_at IS NULL ORDER BY occurred_at, id LIMIT {RowsPerPass}
            FOR UPDATE SKIP LOCKED
            """, connection, transaction);
#pragma warning restore CA2100
        var rows = new List<OutboxRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new OutboxRow(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.GetString(4)));
        }

        return rows;
    }

    private static async Task MarkAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, string assignment, List<Guid> ids,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return;
        }

#pragma warning disable CA2100 // Schema from OutboxSchemas; assignment is a constant chosen above.
        await using var command = new NpgsqlCommand($"UPDATE {schema}.outbox SET {assignment} WHERE id = ANY (@ids)", connection, transaction);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("ids", ids.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static SendMessageBatchRequestEntry ToEntry(OutboxRow row)
    {
        var attributes = new Dictionary<string, MessageAttributeValue>
        {
            [MessageAttributes.Type] = new() { DataType = "String", StringValue = row.Type },
            [MessageAttributes.MessageId] = new() { DataType = "String", StringValue = row.Id.ToString() },
        };
        if (row.TenantId is Guid tenantId)
        {
            attributes[MessageAttributes.TenantId] = new() { DataType = "String", StringValue = tenantId.ToString() };
        }

        return new SendMessageBatchRequestEntry
        {
            Id = row.Id.ToString("N", CultureInfo.InvariantCulture),
            MessageBody = row.Payload,
            MessageAttributes = attributes,
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox {Schema}: SQS rejected message {MessageId} ({Code}: {Reason}); it stays unsent")]
    private static partial void LogSendFailed(ILogger logger, string schema, string messageId, string code, string reason);

    private sealed record OutboxRow(Guid Id, string Queue, string Type, Guid? TenantId, string Payload);
}

/// <summary>Runs the relay continuously in the worker.</summary>
public sealed partial class OutboxRelayService(OutboxRelay relay, IOptions<SqsOptions> options, ILogger<OutboxRelayService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idle = TimeSpan.FromMilliseconds(options.Value.RelayIdleDelayMilliseconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await relay.RelayOnceAsync(stoppingToken).ConfigureAwait(false) == 0)
                {
                    await Task.Delay(idle, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // The relay must survive transient database or SQS failures; the next pass retries.
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogRelayFailed(logger, e);
                await Task.Delay(idle * 5, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox relay pass failed; retrying")]
    private static partial void LogRelayFailed(ILogger logger, Exception exception);
}
