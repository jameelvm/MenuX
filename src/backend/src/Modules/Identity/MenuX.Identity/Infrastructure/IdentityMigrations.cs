using MenuX.Infrastructure.Persistence;

namespace MenuX.Identity.Infrastructure;

/// <summary>The Identity module's SQL migrations (schema `identity`).</summary>
public static class IdentityMigrations
{
    /// <summary>The PostgreSQL schema, which also holds the module's outbox (migration 0006).</summary>
    public const string Schema = "identity";

    public static ModuleMigrations Definition { get; } =
        new("identity", typeof(IdentityMigrations).Assembly, "MenuX.Identity.Migrations.");
}
