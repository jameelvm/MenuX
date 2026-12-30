using MenuX.Infrastructure.Persistence;
using MenuX.Publishing.Domain;
using Npgsql;

namespace MenuX.Publishing.Infrastructure;

/// <summary>
/// The permanent registry of every QR code ever issued (D6-22): a code is reserved here, by its SHA-256, before it is
/// used. Rows are never deleted, so a code never comes back after revocation or the business's deletion.
/// </summary>
public interface IQrCodeRegistry
{
    /// <summary>Reserves the code atomically; false if it (its hash) was ever reserved before.</summary>
    Task<bool> TryReserveAsync(string code, CancellationToken cancellationToken);
}

/// <summary>
/// <c>publishing.qr_code_hashes</c> in PostgreSQL. One insert on its own connection, committed at once: a reservation
/// stays even if the request fails afterwards (the code is then simply never used). The app role may only insert.
/// </summary>
public sealed class PostgresQrCodeRegistry(NpgsqlDataSource dataSource) : IQrCodeRegistry
{
    public async Task<bool> TryReserveAsync(string code, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("INSERT INTO publishing.qr_code_hashes (code_hash) VALUES (@h) ON CONFLICT DO NOTHING");
        command.Parameters.AddWithValue("h", QrCodes.Hash(code));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }
}

/// <summary>The Publishing module's SQL migrations (schema <c>publishing</c>: the QR code registry and the cleanup settings).</summary>
public static class PublishingMigrations
{
    public static ModuleMigrations Definition { get; } =
        new("publishing", typeof(PublishingMigrations).Assembly, "MenuX.Publishing.Migrations.");
}
