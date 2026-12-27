using Npgsql;

namespace MenuX.Host.Migrator;

/// <summary>
/// Operator command for the Super Admin list (D8-7): <c>super-admin add|remove &lt;email&gt;</c> and <c>super-admin list</c>.
/// The only way to change the list. The change and its audit event are one transaction.
/// </summary>
public static class SuperAdminCommand
{
    public const string Name = "super-admin";

    private const string Usage = "Usage: super-admin add <email> | super-admin remove <email> | super-admin list";

    /// <summary>Returns the exit code: 0 done, 1 no such account, 2 wrong use.</summary>
    public static async Task<int> RunAsync(
        string ownerConnectionString, IReadOnlyList<string> args, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        await using var connection = new NpgsqlConnection(ownerConnectionString);
        switch (args)
        {
            case ["list"]:
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await ListAsync(connection, output, cancellationToken).ConfigureAwait(false);
                return 0;
            case ["add" or "remove", var email] when !string.IsNullOrWhiteSpace(email):
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                return await ChangeAsync(connection, email.Trim(), args[0] == "add", output, cancellationToken).ConfigureAwait(false);
            default:
                await output.WriteLineAsync(Usage).ConfigureAwait(false);
                return 2;
        }
    }

    private static async Task ListAsync(NpgsqlConnection connection, TextWriter output, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT email, added_at FROM identity.list_platform_admins()", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!reader.HasRows)
        {
            await output.WriteLineAsync("There are no Super Admins.").ConfigureAwait(false);
        }

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            await output.WriteLineAsync($"{reader.GetString(0)} (since {reader.GetDateTime(1):yyyy-MM-dd})").ConfigureAwait(false);
        }
    }

    private static async Task<int> ChangeAsync(
        NpgsqlConnection connection, string email, bool add, TextWriter output, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        Guid userId;
        bool changed;
        await using (var command = new NpgsqlCommand("SELECT user_id, changed FROM identity.set_platform_admin(@email, @add)", connection, transaction))
        {
            command.Parameters.AddWithValue("email", email);
            command.Parameters.AddWithValue("add", add);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                await output.WriteLineAsync($"No active MenuX account with the email {email}. The person must sign in to MenuX once first.").ConfigureAwait(false);
                return 1;
            }

            userId = reader.GetGuid(0);
            changed = reader.GetBoolean(1);
        }

        if (!changed)
        {
            await output.WriteLineAsync(add ? $"{email} is already a Super Admin." : $"{email} isn't a Super Admin.").ConfigureAwait(false);
            return 0;
        }

        await using (var audit = new NpgsqlCommand("SELECT audit.record_operator_event(@action, 'user', @user)", connection, transaction))
        {
            audit.Parameters.AddWithValue("action", add ? "super_admin.added" : "super_admin.removed");
            audit.Parameters.AddWithValue("user", userId.ToString());
            await audit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync(add ? $"{email} is now a Super Admin." : $"{email} is no longer a Super Admin.").ConfigureAwait(false);
        return 0;
    }
}
