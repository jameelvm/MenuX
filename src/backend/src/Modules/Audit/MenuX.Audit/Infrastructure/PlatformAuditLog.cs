using System.Text.Json;
using MenuX.Audit.Contracts;
using MenuX.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MenuX.Audit.Infrastructure;

/// <summary>Writes platform audit events (<c>tenant_id</c> NULL) as the platform role, in their own transaction.</summary>
internal sealed class PlatformAuditLog(PlatformDataSource platform) : IPlatformAuditLog
{
    public async Task RecordOnceAsync(Guid eventId, AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var command = platform.DataSource.CreateCommand("""
            INSERT INTO audit.audit_events (id, tenant_id, actor_type, action, target_type, target_id, metadata)
            SELECT @id, NULL, 'system', @action, @targetType, @targetId, @metadata
            WHERE NOT EXISTS (SELECT 1 FROM audit.audit_events WHERE id = @id)
            """);
        command.Parameters.AddWithValue("id", eventId);
        command.Parameters.AddWithValue("action", entry.Action);
        command.Parameters.Add(new NpgsqlParameter("targetType", NpgsqlDbType.Text) { Value = (object?)entry.TargetType ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("targetId", NpgsqlDbType.Text) { Value = (object?)entry.TargetId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("metadata", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(entry.Metadata ?? new Dictionary<string, string?>()),
        });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
