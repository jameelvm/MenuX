using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Telemetry;
using MenuX.Infrastructure.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MenuX.Infrastructure.Dynamo;

/// <summary>
/// DynamoDB transactional outbox (ADR-18 §3; doc 07 principle 13): an <c>OUTBOX</c> item written in the
/// same <c>TransactWriteItems</c> as the state change. Key <c>T#{tenantId}#OUTBOX</c> / <c>EVT#{id}</c>;
/// the sparse <c>WorkIndex</c> (<c>GSI2PK = WORK#OUTBOX</c>) lists unsent items for the relay only. The
/// item carries <c>TENANT_*</c> like every other item, so tenant purges remove it (TI-4).
/// </summary>
public static class DynamoOutbox
{
    public const string WorkPartition = "WORK#OUTBOX";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Prepares the outbox write for <paramref name="message"/> (tenant messages only) in <paramref name="table"/>.</summary>
    public static DynamoWrite Message(DynamoItemWriter writer, string table, OutboundMessage message)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(message);
        if (message.TenantId is not Guid tenantId)
        {
            throw new ArgumentException("DynamoDB outbox messages belong to a tenant.", nameof(message));
        }

        if (!QueueNames.All.Contains(message.Queue))
        {
            throw new ArgumentException($"Unknown queue '{message.Queue}'.", nameof(message));
        }

        var id = Guid.CreateVersion7();
        using var activity = MenuXTelemetry.Source.StartActivity($"{message.Queue} publish", ActivityKind.Producer);
        activity?.SetTag(MenuXTelemetry.Keys.MessagingSystem, MenuXTelemetry.SqsSystem);
        activity?.SetTag(MenuXTelemetry.Keys.MessagingOperation, "create");
        activity?.SetTag(MenuXTelemetry.Keys.MessagingDestination, message.Queue);
        activity?.SetTag(MenuXTelemetry.Keys.MessagingMessageId, id.ToString());
        activity?.SetTag(MenuXTelemetry.Keys.MessageType, message.Type);
        activity?.SetTag(MenuXTelemetry.Keys.TenantId, tenantId.ToString());
        var (traceParent, traceState) = TracePropagation.Inject(activity?.Context ?? Activity.Current?.Context ?? default);

        var now = DateTimeOffset.UtcNow;
        var attributes = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new("OUTBOX"),
            ["messageId"] = new(id.ToString("D")),
            ["queue"] = new(message.Queue),
            ["type"] = new(message.Type),
            ["payload"] = new(JsonSerializer.Serialize(message.Payload, Json)),
            ["createdAt"] = new(now.ToString("O", CultureInfo.InvariantCulture)),
            [DynamoKeys.Gsi2Pk] = new(WorkPartition),
            [DynamoKeys.Gsi2Sk] = new($"{now:O}#{id:D}"),
        };
        if (traceParent is not null)
        {
            attributes["traceParent"] = new(traceParent);
        }

        if (traceState is { Length: > 0 })
        {
            attributes["traceState"] = new(traceState);
        }

        return writer.Create(table, Key(tenantId, id), attributes);
    }

    public static DynamoItemKey Key(Guid tenantId, Guid messageId) =>
        new($"{DynamoKeys.TenantPartition(tenantId)}#OUTBOX", DynamoKeys.Key("EVT", messageId.ToString("D")));
}

/// <summary>
/// Relay for DynamoDB outbox items (ADR-18 §3): reads unsent items from the keys-only <c>WorkIndex</c> of
/// every table registered with <see cref="DynamoTableDefinition.HasOutbox"/>, sends them to SQS with the
/// same attributes as the PostgreSQL relay, then marks them sent (removes the WorkIndex attributes, sets a
/// <c>ttl</c>). Marking goes through <see cref="DynamoItemWriter"/> in a scope with the item's tenant.
/// A crash after sending but before marking sends the message again: delivery is at least once.
/// </summary>
public sealed partial class DynamoOutboxRelay(
    IAmazonDynamoDB dynamo, IAmazonSQS sqs, SqsQueueDirectory queues, DynamoTableRegistry tables, IOptions<DynamoOptions> options,
    IServiceScopeFactory scopes, ILogger<DynamoOutboxRelay> logger)
{
    public const int ItemsPerPass = 100;
    private const int SqsBatchSize = 10;
    private static readonly TimeSpan SentRetention = TimeSpan.FromDays(7);

    /// <summary>One pass over every outbox table; returns the number of messages sent.</summary>
    public async Task<int> RelayOnceAsync(CancellationToken cancellationToken = default)
    {
        var sent = 0;
        foreach (var table in tables.All.Where(t => t.HasOutbox))
        {
            sent += await RelayTableAsync(table, cancellationToken).ConfigureAwait(false);
        }

        return sent;
    }

    private async Task<int> RelayTableAsync(DynamoTableDefinition table, CancellationToken cancellationToken)
    {
        var tableName = options.Value.TableName(table.Name);
        List<Dictionary<string, AttributeValue>> items;
        using (TelemetryServiceCollectionExtensions.SuppressPollingSpans())
        {
            var keys = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = tableName,
                IndexName = DynamoKeys.WorkIndex,
                KeyConditionExpression = "#p = :p",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#p"] = DynamoKeys.Gsi2Pk },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":p"] = new(DynamoOutbox.WorkPartition) },
                Limit = ItemsPerPass,
            }, cancellationToken).ConfigureAwait(false);
            items = await LoadAsync(tableName, keys.Items ?? [], cancellationToken).ConfigureAwait(false);
        }

        var tableTag = new KeyValuePair<string, object?>(MenuXTelemetry.Keys.Schema, $"dynamo:{table.Name}");
        MenuXTelemetry.OutboxUnsent.Record(items.Count, tableTag);
        if (items.Count == 0)
        {
            return 0;
        }

        var rows = items.Select(Row.From).ToList();
        using var activity = MenuXTelemetry.Source.StartActivity(
            "outbox relay", ActivityKind.Internal, parentContext: default,
            links: rows.Select(r => TracePropagation.Extract(r.TraceParent, r.TraceState)).Where(c => c != default).Select(c => new ActivityLink(c)));
        activity?.SetTag(MenuXTelemetry.Keys.Schema, $"dynamo:{table.Name}");
        activity?.SetTag(MenuXTelemetry.Keys.MessagingBatchCount, rows.Count);

        var sent = new List<Row>();
        foreach (var group in rows.GroupBy(r => r.Queue, StringComparer.Ordinal))
        {
            var url = await queues.GetUrlAsync(group.Key, cancellationToken).ConfigureAwait(false);
            var queueTag = new KeyValuePair<string, object?>(MenuXTelemetry.Keys.MessagingDestination, group.Key);
            foreach (var chunk in group.Chunk(SqsBatchSize))
            {
                var response = await sqs.SendMessageBatchAsync(new SendMessageBatchRequest
                {
                    QueueUrl = url,
                    Entries = [.. chunk.Select(ToEntry)],
                }, cancellationToken).ConfigureAwait(false);
                var ok = (response.Successful ?? []).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
                sent.AddRange(chunk.Where(r => ok.Contains(r.MessageId.ToString("N"))));
                MenuXTelemetry.OutboxSent.Add(ok.Count, queueTag);
                foreach (var failure in response.Failed ?? [])
                {
                    MenuXTelemetry.OutboxSendFailed.Add(1, queueTag);
                    LogSendFailed(logger, table.Name, failure.Id, failure.Code, failure.Message);
                }
            }
        }

        var ttl = DateTimeOffset.UtcNow.Add(SentRetention).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        foreach (var tenantGroup in sent.GroupBy(r => r.TenantId))
        {
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenantGroup.Key, null));
                var writer = scope.ServiceProvider.GetRequiredService<DynamoItemWriter>();
                foreach (var row in tenantGroup)
                {
                    try
                    {
                        await writer.ExecuteAsync(writer.Update(table.Name, row.Key, new DynamoUpdate()
                            .Remove(DynamoKeys.Gsi2Pk).Remove(DynamoKeys.Gsi2Sk)
                            .Set("sentAt", new AttributeValue(DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)))
                            .Set("ttl", new AttributeValue { N = ttl })), cancellationToken).ConfigureAwait(false);
                    }
                    catch (ConditionalCheckFailedException)
                    {
                        // Purged meanwhile: nothing left to mark.
                    }
                }
            }
        }

        return sent.Count;
    }

    private async Task<List<Dictionary<string, AttributeValue>>> LoadAsync(
        string tableName, List<Dictionary<string, AttributeValue>> keys, CancellationToken cancellationToken)
    {
        var result = new List<Dictionary<string, AttributeValue>>();
        foreach (var chunk in keys.Chunk(100))
        {
            var pending = new Dictionary<string, KeysAndAttributes>
            {
                [tableName] = new()
                {
                    Keys = [.. chunk.Select(k => new Dictionary<string, AttributeValue> { [DynamoKeys.Pk] = k[DynamoKeys.Pk], [DynamoKeys.Sk] = k[DynamoKeys.Sk] })],
                    ConsistentRead = true,
                },
            };
            for (var attempt = 0; pending.Count > 0 && attempt < 8; attempt++)
            {
                var response = await dynamo.BatchGetItemAsync(new BatchGetItemRequest { RequestItems = pending }, cancellationToken).ConfigureAwait(false);
                result.AddRange((response.Responses?.GetValueOrDefault(tableName) ?? []).Where(i => i.ContainsKey(DynamoKeys.Gsi2Pk)));
                pending = response.UnprocessedKeys is { Count: > 0 } unprocessed ? unprocessed : [];
            }
        }

        return [.. result.OrderBy(i => i[DynamoKeys.Gsi2Sk].S, StringComparer.Ordinal)];
    }

    private static SendMessageBatchRequestEntry ToEntry(Row row)
    {
        var attributes = new Dictionary<string, MessageAttributeValue>
        {
            [MessageAttributes.Type] = new() { DataType = "String", StringValue = row.Type },
            [MessageAttributes.MessageId] = new() { DataType = "String", StringValue = row.MessageId.ToString() },
            [MessageAttributes.TenantId] = new() { DataType = "String", StringValue = row.TenantId.ToString() },
        };
        if (row.TraceParent is { } traceParent)
        {
            attributes[TracePropagation.TraceParent] = new() { DataType = "String", StringValue = traceParent };
        }

        if (row.TraceState is { Length: > 0 } traceState)
        {
            attributes[TracePropagation.TraceState] = new() { DataType = "String", StringValue = traceState };
        }

        return new SendMessageBatchRequestEntry { Id = row.MessageId.ToString("N"), MessageBody = row.Payload, MessageAttributes = attributes };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "DynamoDB outbox {Table}: SQS rejected message {MessageId} ({Code}: {Reason}); it stays unsent")]
    private static partial void LogSendFailed(ILogger logger, string table, string messageId, string code, string reason);

    private sealed record Row(DynamoItemKey Key, Guid MessageId, Guid TenantId, string Queue, string Type, string Payload, string? TraceParent, string? TraceState)
    {
        public static Row From(Dictionary<string, AttributeValue> i) => new(
            new DynamoItemKey(i[DynamoKeys.Pk].S, i[DynamoKeys.Sk].S),
            Guid.Parse(i["messageId"].S),
            Guid.Parse(i[DynamoKeys.TenantPk].S[2..]),
            i["queue"].S, i["type"].S, i["payload"].S,
            i.GetValueOrDefault("traceParent")?.S, i.GetValueOrDefault("traceState")?.S);
    }
}

/// <summary>Runs the DynamoDB outbox relay continuously in the worker.</summary>
public sealed partial class DynamoOutboxRelayService(DynamoOutboxRelay relay, IOptions<SqsOptions> options, ILogger<DynamoOutboxRelayService> logger) : BackgroundService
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
#pragma warning disable CA1031 // The relay must survive transient DynamoDB or SQS failures; the next pass retries.
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogRelayFailed(logger, e);
                await Task.Delay(idle, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "DynamoDB outbox relay pass failed; retrying")]
    private static partial void LogRelayFailed(ILogger logger, Exception exception);
}
