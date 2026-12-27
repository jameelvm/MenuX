using System.Diagnostics;
using System.Text.Json;
using MenuX.Audit.Contracts;
using MenuX.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MenuX.Audit.Infrastructure;

/// <summary>Super Admin events through the narrow functions of migration 0005, in the request's unit of work.</summary>
internal sealed class SuperAdminAuditLog(PostgresUnitOfWork unitOfWork) : ISuperAdminAuditLog
{
    public async Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var (connection, transaction) = unitOfWork.GetOrStart();
        await using var command = new NpgsqlCommand(
            "SELECT audit.record_super_admin_event(@action, @targetType, @targetId, @correlation, @metadata)", connection, transaction);
        command.Parameters.AddWithValue("action", entry.Action);
        command.Parameters.Add(new NpgsqlParameter("targetType", NpgsqlDbType.Text) { Value = (object?)entry.TargetType ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("targetId", NpgsqlDbType.Text) { Value = (object?)entry.TargetId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("correlation", NpgsqlDbType.Text) { Value = (object?)Activity.Current?.TraceId.ToString() ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("metadata", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(entry.Metadata ?? new Dictionary<string, string?>()),
        });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SuperAdminEvent>> ListAsync(string targetType, string targetId, int limit, CancellationToken cancellationToken = default)
    {
        var (connection, transaction) = unitOfWork.GetOrStart();
        await using var command = new NpgsqlCommand(
            "SELECT occurred_at, actor_id, action, metadata::text FROM audit.super_admin_events(@type, @id, @limit)", connection, transaction);
        command.Parameters.AddWithValue("type", targetType);
        command.Parameters.AddWithValue("id", targetId);
        command.Parameters.AddWithValue("limit", limit);
        var events = new List<SuperAdminEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(new SuperAdminEvent(
                reader.GetFieldValue<DateTimeOffset>(0), reader.GetGuid(1), reader.GetString(2),
                JsonSerializer.Deserialize<Dictionary<string, string?>>(reader.GetString(3)) ?? []));
        }

        return events;
    }
}
