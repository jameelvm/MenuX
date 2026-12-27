using MenuX.Audit.Infrastructure;
using MenuX.Host.Migrator;
using MenuX.Identity.Infrastructure;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Web;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Infrastructure;

// Usage: set MENUX_OWNER_CONNECTION (schema-owner role), then run this project: without arguments it applies the
// migrations; "super-admin add|remove <email>" and "super-admin list" manage the Super Admins (D8-7).
var connectionString = Environment.GetEnvironmentVariable("MENUX_OWNER_CONNECTION");
if (string.IsNullOrWhiteSpace(connectionString))
{
    await Console.Error.WriteLineAsync("MENUX_OWNER_CONNECTION is not set (connection string for the schema-owner role).");
    return 2;
}

if (args is [SuperAdminCommand.Name, .. var superAdminArgs])
{
    return await SuperAdminCommand.RunAsync(connectionString, superAdminArgs, Console.Out);
}

if (args.Length > 0)
{
    await Console.Error.WriteLineAsync($"Unknown command '{args[0]}'.");
    return 2;
}

var applied = await SqlMigrationRunner.ApplyAsync(connectionString, MigrationCatalog.All);
Console.WriteLine(applied.Count == 0 ? "Database is up to date." : $"Applied: {string.Join(", ", applied)}");
return 0;

namespace MenuX.Host.Migrator
{
    /// <summary>Module migrations in dependency order.</summary>
    public static class MigrationCatalog
    {
        public static IReadOnlyList<ModuleMigrations> All { get; } =
        [
            TenancyMigrations.Definition,
            IdentityMigrations.Definition,
            AuditMigrations.Definition,
            RateLimitMigrations.Definition,
            PublishingMigrations.Definition,
        ];
    }
}
