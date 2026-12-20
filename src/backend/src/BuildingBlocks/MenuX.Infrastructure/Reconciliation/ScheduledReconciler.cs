using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Infrastructure.Reconciliation;

/// <summary>
/// One repair sweep of a module, run by the <see cref="ScheduledReconciler"/> (doc 04 §4.1; D5-18, D6-15). It must be
/// idempotent and touch only rebuildable state through the module's own conditional writes, so running it twice, or on
/// two workers at once, is harmless. Returns the number of repairs made (0 = nothing was wrong).
/// </summary>
public interface IReconcilerSweep
{
    /// <summary>A short name for logs and metrics.</summary>
    string Name { get; }

    Task<int> RunOnceAsync(CancellationToken cancellationToken);
}

public sealed class ReconcilerOptions
{
    public const string Section = "Reconciler";

    /// <summary>[A] Doc 04 §4.1: every 5 minutes.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>The outcome of one pass: whether it ran (another worker may hold the lock) and the repairs per sweep.</summary>
public sealed record ReconcilerPass(bool Ran, IReadOnlyDictionary<string, int> Repairs, IReadOnlyList<string> Failed);

/// <summary>
/// The scheduled reconciler (D6-15): runs every registered <see cref="IReconcilerSweep"/> in registration order.
/// <list type="bullet">
/// <item>Only one worker sweeps at a time: a PostgreSQL session advisory lock, tried without waiting. A worker that
/// doesn't get it skips the pass (the sweeps are idempotent, so this only saves work).</item>
/// <item>A failing sweep is logged and counted, and the others still run; the next pass retries it.</item>
/// <item>Every repair is logged and counted (<c>menux.reconciler.repairs</c>): the local alarm.</item>
/// </list>
/// </summary>
public sealed partial class ScheduledReconciler(IEnumerable<IReconcilerSweep> sweeps, PlatformDataSource platform, ILogger<ScheduledReconciler> logger)
{
    /// <summary>The advisory lock key (any fixed number shared by every worker; "MenuXRec").</summary>
    public const long AdvisoryLockKey = 0x4D656E7558526563;

    public async Task<ReconcilerPass> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var connection = await platform.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            if (!await LockAsync(connection, "SELECT pg_try_advisory_lock(@k)", cancellationToken).ConfigureAwait(false))
            {
                LogSkipped(logger);
                return new ReconcilerPass(false, new Dictionary<string, int>(StringComparer.Ordinal), []);
            }

            var repairs = new Dictionary<string, int>(StringComparer.Ordinal);
            var failed = new List<string>();
            try
            {
                foreach (var sweep in sweeps)
                {
                    try
                    {
                        var count = await sweep.RunOnceAsync(cancellationToken).ConfigureAwait(false);
                        repairs[sweep.Name] = count;
                        if (count > 0)
                        {
                            MenuXTelemetry.ReconcilerRepairs.Add(count, new KeyValuePair<string, object?>(MenuXTelemetry.Keys.Module, sweep.Name));
                            LogRepaired(logger, sweep.Name, count);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
#pragma warning disable CA1031 // One failing sweep must not stop the others; the next pass retries it.
                    catch (Exception e)
#pragma warning restore CA1031
                    {
                        failed.Add(sweep.Name);
                        MenuXTelemetry.ReconcilerFailures.Add(1, new KeyValuePair<string, object?>(MenuXTelemetry.Keys.Module, sweep.Name));
                        LogSweepFailed(logger, e, sweep.Name);
                    }
                }
            }
            finally
            {
                // Released explicitly: a pooled connection keeps session state until it is reset.
                await LockAsync(connection, "SELECT pg_advisory_unlock(@k)", CancellationToken.None).ConfigureAwait(false);
            }

            return new ReconcilerPass(true, repairs, failed);
        }
    }

    private static async Task<bool> LockAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("k", AdvisoryLockKey);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reconciler pass skipped: another worker holds the lock")]
    private static partial void LogSkipped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reconciler sweep {Sweep} made {Count} repair(s): something didn't happen on its own")]
    private static partial void LogRepaired(ILogger logger, string sweep, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reconciler sweep {Sweep} failed; the next pass retries it")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception, string sweep);
}

/// <summary>Runs the reconciler on its interval in the worker; the first pass right after start.</summary>
public sealed partial class ScheduledReconcilerService(
    ScheduledReconciler reconciler, IOptions<ReconcilerOptions> options, ILogger<ScheduledReconcilerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.Interval);
        do
        {
            try
            {
                await reconciler.RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // The next interval retries (e.g. PostgreSQL unavailable for the lock).
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogPassFailed(logger, e);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Reconciler pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}

public static class ReconcilerServiceCollectionExtensions
{
    /// <summary>
    /// Worker only (needs the platform data source): the scheduled reconciler, optionally as a hosted service. Modules
    /// add their sweeps with <see cref="AddReconcilerSweep{TSweep}"/>.
    /// </summary>
    public static IServiceCollection AddMenuXReconciler(this IServiceCollection services, IConfiguration configuration, bool runInBackground = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.Configure<ReconcilerOptions>(configuration.GetSection(ReconcilerOptions.Section));
        services.AddSingleton<ScheduledReconciler>();
        if (runInBackground)
        {
            services.AddHostedService<ScheduledReconcilerService>();
        }

        return services;
    }

    public static IServiceCollection AddReconcilerSweep<TSweep>(this IServiceCollection services)
        where TSweep : class, IReconcilerSweep
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<TSweep>();
        services.AddSingleton<IReconcilerSweep>(sp => sp.GetRequiredService<TSweep>());
        return services;
    }
}
