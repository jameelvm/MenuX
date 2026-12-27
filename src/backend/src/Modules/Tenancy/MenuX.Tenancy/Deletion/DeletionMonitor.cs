using MenuX.Infrastructure.Deletion;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace MenuX.Tenancy.Deletion;

/// <summary>State of a business in the monitor. Derived, not stored (D8-7).</summary>
public static class DeletionStates
{
    /// <summary>The 30 days; the owner can still cancel.</summary>
    public const string Waiting = "waiting";
    public const string Erasing = "erasing";

    /// <summary>Every stage is done; the supervisor closes the job in its next pass.</summary>
    public const string Finishing = "finishing";
    public const string Completed = "completed";
}

/// <summary>State of one stage (a module's erase).</summary>
public static class DeletionStageStates
{
    public const string Waiting = "waiting";

    /// <summary>Publishing goes first; the others start after its first erase.</summary>
    public const string WaitingForPublishing = "waiting_for_publishing";
    public const string Running = "running";
    public const string Checking = "checking";
    public const string Retrying = "retrying";
    public const string Done = "done";
}

public sealed record DeletionStage(
    string Module, string State, int? Check, bool NeedsAttention, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt,
    DateTimeOffset? NextAttemptAt, int FailuresInARow, int TotalFailures, DateTimeOffset? LastFailedAt, string? LastFailureCode);

/// <summary><see cref="Name"/> is null once the business is erased.</summary>
public sealed record BusinessDeletion(
    Guid BusinessId, string? Name, string State, bool NeedsAttention, DateTimeOffset RequestedAt, DateTimeOffset EraseAfter,
    DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, IReadOnlyList<DeletionStage> Stages);

/// <summary>
/// Reads the deletion progress for Super Admins (D8-7) with its own login <c>menux_monitor</c>: read-only, no BYPASSRLS, only
/// businesses with a deletion and only safe columns. Never the request's unit of work and never the worker's login.
/// </summary>
public sealed class DeletionMonitor(NpgsqlDataSource dataSource, IOptions<TenantDeletionOptions> options, TimeProvider time) : IAsyncDisposable
{
    /// <summary>The module that is erased first (<see cref="ITenantDataPurge.RunsFirst"/>). The purges exist only in the worker; a test compares them.</summary>
    public const string FirstModule = "publishing";

    public ValueTask DisposeAsync() => dataSource.DisposeAsync();

    /// <summary>Open deletions first, then the latest completed ones.</summary>
    public async Task<IReadOnlyList<BusinessDeletion>> ReadAsync(Guid? businessId, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Both reads from one snapshot, so a business and its stages always fit together.
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var stages = await ReadStagesAsync(connection, transaction, businessId, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            SELECT tenant_id, display_name, status, requested_at, grace_until, started_at, completed_at
            FROM tenancy.deletion_monitor_businesses
            WHERE requested_at IS NOT NULL AND (@id IS NULL OR tenant_id = @id)
            ORDER BY completed_at DESC NULLS FIRST, requested_at LIMIT @limit
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = (object?)businessId ?? DBNull.Value });
        command.Parameters.AddWithValue("limit", limit);
        var now = time.GetUtcNow();
        var result = new List<BusinessDeletion>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            var requestedAt = reader.GetFieldValue<DateTimeOffset>(3);
            result.Add(Describe(
                id, reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), requestedAt,
                Time(reader, 4) ?? requestedAt + options.Value.GracePeriod, Time(reader, 5), Time(reader, 6),
                stages.GetValueOrDefault(id) ?? [], now, options.Value));
        }

        return result;
    }

    internal static BusinessDeletion Describe(
        Guid id, string? name, string status, DateTimeOffset requestedAt, DateTimeOffset eraseAfter, DateTimeOffset? startedAt,
        DateTimeOffset? completedAt, IReadOnlyList<StageRow> rows, DateTimeOffset now, TenantDeletionOptions options)
    {
        if (status == Contracts.TenantStatuses.Deleted)
        {
            return new(id, null, DeletionStates.Completed, false, requestedAt, eraseAfter, startedAt, completedAt, []);
        }

        // Two missed supervisor passes: the worker is down or something is stuck.
        var overdue = now - (2 * options.SupervisorInterval);
        if (startedAt is null)
        {
            return new(id, name, DeletionStates.Waiting, eraseAfter < overdue, requestedAt, eraseAfter, null, null, []);
        }

        var publishingIsOpen = rows.Any(r => r is { Module: FirstModule, VerifyStage: 0 });
        var stages = rows
            .OrderBy(r => r.Module != FirstModule).ThenBy(r => r.Module, StringComparer.Ordinal)
            .Select(r => Describe(r, publishingIsOpen && r.Module != FirstModule, now, overdue, options)).ToList();
        var finishing = rows.Count > 0 && rows.All(r => r.Status == "done");
        var attention = finishing ? rows.Max(r => r.UpdatedAt) < overdue : stages.Any(s => s.NeedsAttention);
        return new(id, name, finishing ? DeletionStates.Finishing : DeletionStates.Erasing, attention, requestedAt, eraseAfter, startedAt, null, stages);
    }

    private static DeletionStage Describe(StageRow row, bool blocked, DateTimeOffset now, DateTimeOffset overdue, TenantDeletionOptions options)
    {
        var state = row.Status switch
        {
            "done" => DeletionStageStates.Done,
            "running" => row.VerifyStage > 0 ? DeletionStageStates.Checking : DeletionStageStates.Running,
            "verifying" => DeletionStageStates.Checking,
            _ when blocked && row.StartedAt is null => DeletionStageStates.WaitingForPublishing,
            _ when row.Failures > 0 => DeletionStageStates.Retrying, // 'failed', or 'pending' once the retry is sent
            _ => DeletionStageStates.Waiting,
        };

        // Stuck (D8-7): three failures in a row, an expired lease or an overdue task. A check that is due runs even while others wait.
        var attention = state != DeletionStageStates.Done && (row.Failures >= options.AlarmAfterFailures
            || (row.Status == "running" ? row.LeaseUntil < now : !blocked && row.NextAttemptAt < overdue));
        return new(
            row.Module, state, state == DeletionStageStates.Checking ? row.VerifyStage : null, attention, row.StartedAt,
            state == DeletionStageStates.Done ? row.UpdatedAt : null, // a done row never changes again
            row.Status is "done" or "running" || blocked ? null : row.Status == "verifying" ? row.VerifyAfter : row.NextAttemptAt,
            row.Failures, row.TotalFailures, row.LastFailedAt,
            row.LastFailureCode is null || PurgeFailureCodes.All.Contains(row.LastFailureCode) ? row.LastFailureCode : PurgeFailureCodes.Unexpected);
    }

    private static async Task<Dictionary<Guid, List<StageRow>>> ReadStagesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid? businessId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT tenant_id, module, status, verify_stage, verify_after, lease_until, next_attempt_at, failures, total_failures,
                   started_at, last_failed_at, last_failure_code, updated_at
            FROM tenancy.deletion_monitor_stages WHERE @id IS NULL OR tenant_id = @id
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = (object?)businessId ?? DBNull.Value });
        var stages = new Dictionary<Guid, List<StageRow>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            if (!stages.TryGetValue(id, out var rows))
            {
                stages[id] = rows = [];
            }

            rows.Add(new StageRow(
                reader.GetString(1), reader.GetString(2), reader.GetInt16(3), Time(reader, 4), Time(reader, 5), Time(reader, 6),
                reader.GetInt32(7), reader.GetInt32(8), Time(reader, 9), Time(reader, 10),
                reader.IsDBNull(11) ? null : reader.GetString(11), reader.GetFieldValue<DateTimeOffset>(12)));
        }

        return stages;
    }

    private static DateTimeOffset? Time(NpgsqlDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);

    internal sealed record StageRow(
        string Module, string Status, int VerifyStage, DateTimeOffset? VerifyAfter, DateTimeOffset? LeaseUntil, DateTimeOffset? NextAttemptAt,
        int Failures, int TotalFailures, DateTimeOffset? StartedAt, DateTimeOffset? LastFailedAt, string? LastFailureCode, DateTimeOffset UpdatedAt);
}
