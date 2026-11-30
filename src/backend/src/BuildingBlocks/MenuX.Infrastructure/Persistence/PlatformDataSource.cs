using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MenuX.Infrastructure.Persistence;

/// <summary>
/// Connections as the platform role (<c>menux_platform</c>, BYPASSRLS): only for platform jobs in the
/// worker — outbox relay, tenant purge and the deletion supervisor (doc 08 §4.1, doc 09 §4.2). Never
/// registered in the API host, so request code can't bypass Row-Level Security.
/// </summary>
public sealed class PlatformDataSource(NpgsqlDataSource dataSource) : IAsyncDisposable
{
    public NpgsqlDataSource DataSource { get; } = dataSource;

    /// <summary>Opens a connection and begins a transaction.</summary>
    public async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> BeginAsync(CancellationToken cancellationToken = default)
    {
        var connection = await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            return (connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();
}

public static class PlatformPersistenceServiceCollectionExtensions
{
    /// <summary>Registers the platform-role data source (worker host only).</summary>
    public static IServiceCollection AddMenuXPlatformPersistence(this IServiceCollection services, Func<IServiceProvider, string> platformConnectionString)
    {
        ArgumentNullException.ThrowIfNull(platformConnectionString);
        services.AddSingleton(sp => new PlatformDataSource(NpgsqlDataSource.Create(platformConnectionString(sp))));
        return services;
    }
}
