using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Web;
using Npgsql;

namespace MenuX.Identity.Infrastructure;

/// <summary>Asks the database about the user of the request's transaction; the list itself can't be read (migration 0008).</summary>
internal sealed class SuperAdminCheck(PostgresUnitOfWork unitOfWork) : ISuperAdminCheck
{
    public async Task<bool> IsSuperAdminAsync(CancellationToken cancellationToken = default)
    {
        var (connection, transaction) = unitOfWork.GetOrStart();
        await using var command = new NpgsqlCommand("SELECT identity.is_platform_admin()", connection, transaction);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }
}
