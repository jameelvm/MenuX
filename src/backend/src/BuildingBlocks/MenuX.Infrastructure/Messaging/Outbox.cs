using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Telemetry;
using Npgsql;
using NpgsqlTypes;

namespace MenuX.Infrastructure.Messaging;

/// <summary>
/// A message to send after the transaction commits. Messages carry identifiers only (tenant, entity/job
/// ID, version), never content (ADR-18 §4).
/// </summary>
public sealed record OutboundMessage(string Queue, string Type, Guid? TenantId, object Payload);

/// <summary>
/// Transactional outbox (ADR-18 §3): writes the message into <c>&lt;schema&gt;.outbox</c> in the same
/// transaction as the state change. The relay sends it to SQS after commit. The outbox is a send buffer,
/// not the job queue.
/// </summary>
public interface IOutbox
{
    /// <summary>Adds the message to the module's outbox in the current unit of work; returns the message ID.</summary>
    Task<Guid> EnqueueAsync(string schema, OutboundMessage message, CancellationToken cancellationToken = default);
}

/// <summary>The PostgreSQL schemas that have an outbox table; the relay drains exactly these.</summary>
public sealed partial class OutboxSchemas
{
    private readonly HashSet<string> _schemas = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> All => _schemas;

    public void Add(string schema)
    {
        if (!IsValidName(schema))
        {
            throw new ArgumentException($"Invalid schema name '{schema}'.", nameof(schema));
        }

        _schemas.Add(schema);
    }

    /// <summary>Schema names are interpolated into SQL, so only registered, lowercase names are accepted.</summary>
    public string Require(string schema) =>
        _schemas.Contains(schema) ? schema : throw new InvalidOperationException($"Schema '{schema}' has no registered outbox.");

    public static bool IsValidName(string schema) => schema is not null && SchemaName().IsMatch(schema);

    [GeneratedRegex(@"^[a-z][a-z_]{0,30}\z")]
    private static partial Regex SchemaName();
}

public static class OutboxWriter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Writes an outbox row on an existing connection and transaction (e.g. a platform job's transaction).</summary>
    public static async Task<Guid> WriteAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, OutboundMessage message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!OutboxSchemas.IsValidName(schema))
        {
            throw new ArgumentException($"Invalid schema name '{schema}'.", nameof(schema));
        }

        if (!QueueNames.All.Contains(message.Queue))
        {
            throw new ArgumentException($"Unknown queue '{message.Queue}'.", nameof(message));
        }

        var id = Guid.CreateVersion7();

        // Producer span: its context travels with the message (outbox row → SQS attributes → consumer span).
        using var activity = MenuXTelemetry.Source.StartActivity($"{message.Queue} publish", ActivityKind.Producer);
        activity?.SetTag(MenuXTelemetry.Keys.MessagingSystem, MenuXTelemetry.SqsSystem);
        activity?.SetTag(MenuXTelemetry.Keys.MessagingOperation, "create");
        activity?.SetTag(MenuXTelemetry.Keys.MessagingDestination, message.Queue);
        activity?.SetTag(MenuXTelemetry.Keys.MessagingMessageId, id.ToString());
        activity?.SetTag(MenuXTelemetry.Keys.MessageType, message.Type);
        if (message.TenantId is Guid tenant)
        {
            activity?.SetTag(MenuXTelemetry.Keys.TenantId, tenant.ToString());
        }

        var (traceParent, traceState) = TracePropagation.Inject(activity?.Context ?? Activity.Current?.Context ?? default);

#pragma warning disable CA2100 // The schema name is validated above (lowercase identifier); values are parameters.
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {schema}.outbox (id, queue, type, tenant_id, payload, trace_parent, trace_state) VALUES (@id, @queue, @type, @tenant, @payload, @tp, @ts)",
            connection, transaction);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("queue", message.Queue);
        command.Parameters.AddWithValue("type", message.Type);
        command.Parameters.AddWithValue("tenant", (object?)message.TenantId ?? DBNull.Value);
        command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(message.Payload, Json) });
        command.Parameters.AddWithValue("tp", (object?)traceParent ?? DBNull.Value);
        command.Parameters.AddWithValue("ts", (object?)traceState ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }
}

/// <summary>Outbox on the request's (or job's) shared unit of work, as the application role (RLS applies).</summary>
internal sealed class PostgresOutbox(PostgresUnitOfWork unitOfWork, OutboxSchemas schemas) : IOutbox
{
    public Task<Guid> EnqueueAsync(string schema, OutboundMessage message, CancellationToken cancellationToken = default)
    {
        var (connection, transaction) = unitOfWork.GetOrStart();
        return OutboxWriter.WriteAsync(connection, transaction, schemas.Require(schema), message, cancellationToken);
    }
}
