using MenuX.Infrastructure.Persistence;
using Npgsql;

namespace MenuX.Publishing.Infrastructure;

/// <summary>What an age would clean up: versions, and the businesses they belong to.</summary>
public sealed record VersionCleanupCount(int AgeMonths, int Versions, int Businesses);

/// <summary>The settings as the worker reads them; <paramref name="LastRunAt"/> is its last daily pass.</summary>
public sealed record VersionCleanupPlan(bool Enabled, int AgeMonths, DateTimeOffset? LastRunAt);

/// <summary>The worker's side of the settings (migration publishing/0002): reads them, stores the counts.</summary>
public sealed class VersionCleanupPlanStore(PlatformDataSource platform)
{
    public async Task<VersionCleanupPlan> ReadAsync(CancellationToken ct)
    {
        await using var command = platform.DataSource.CreateCommand("SELECT enabled, age_months, last_run_at FROM publishing.version_cleanup_settings");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new VersionCleanupPlan(reader.GetBoolean(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2))
            : throw new InvalidOperationException("The version cleanup settings are missing.");
    }

    /// <summary>The pass is done: its counts and its time, together.</summary>
    public async Task CompleteRunAsync(IReadOnlyList<VersionCleanupCount> counts, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(counts);
        var (connection, transaction) = await platform.BeginAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            await using var command = new NpgsqlCommand("""
                DELETE FROM publishing.version_cleanup_counts;
                INSERT INTO publishing.version_cleanup_counts (age_months, versions, businesses) SELECT * FROM unnest(@ages, @versions, @businesses);
                UPDATE publishing.version_cleanup_settings SET last_run_at = @now;
                """, connection, transaction);
            command.Parameters.AddWithValue("ages", counts.Select(c => c.AgeMonths).ToArray());
            command.Parameters.AddWithValue("versions", counts.Select(c => c.Versions).ToArray());
            command.Parameters.AddWithValue("businesses", counts.Select(c => c.Businesses).ToArray());
            command.Parameters.AddWithValue("now", now.ToUniversalTime());
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
    }
}

/// <summary>The settings as a Super Admin sees them.</summary>
public sealed record VersionCleanupState(bool Enabled, int AgeMonths, long Version, DateTimeOffset? CountedAt, IReadOnlyList<VersionCleanupCount> Counts);

/// <summary>The API's side: only through the functions that check the Super Admin list, in the request's transaction.</summary>
public sealed class VersionCleanupSettings(PostgresUnitOfWork uow)
{
    public async Task<VersionCleanupState> ReadAsync(CancellationToken ct)
    {
        var (connection, transaction) = uow.GetOrStart();
        await using var command = new NpgsqlCommand(
            "SELECT enabled, age_months, row_version, last_run_at, count_ages, count_versions, count_businesses FROM publishing.super_admin_version_cleanup()",
            connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The version cleanup settings are missing.");
        }

        var (ages, versions, businesses) = (reader.GetFieldValue<int[]>(4), reader.GetFieldValue<int[]>(5), reader.GetFieldValue<int[]>(6));
        return new VersionCleanupState(reader.GetBoolean(0), reader.GetInt32(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
            [.. ages.Select((age, i) => new VersionCleanupCount(age, versions[i], businesses[i]))]);
    }

    /// <summary>False if someone else saved after <paramref name="version"/> was read.</summary>
    public async Task<bool> TrySaveAsync(bool enabled, int ageMonths, long version, CancellationToken ct)
    {
        var (connection, transaction) = uow.GetOrStart();
        await using var command = new NpgsqlCommand("SELECT publishing.super_admin_set_version_cleanup(@enabled, @age, @version)", connection, transaction);
        command.Parameters.AddWithValue("enabled", enabled);
        command.Parameters.AddWithValue("age", ageMonths);
        command.Parameters.AddWithValue("version", version);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }
}
