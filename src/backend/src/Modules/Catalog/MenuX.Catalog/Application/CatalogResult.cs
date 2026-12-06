using MenuX.Tenancy.Contracts;

namespace MenuX.Catalog.Application;

public enum CatalogOutcome
{
    Ok,
    Created,
    NotFound,
    Invalid,
    Conflict,
}

/// <summary>
/// The result of a catalog workflow, free of HTTP types; the endpoints map it to status codes
/// (doc 05 §3a rule 3/4).
/// </summary>
public sealed record CatalogResult<T>(CatalogOutcome Outcome, T? Value = default, IDictionary<string, string[]>? Errors = null, long? CurrentVersion = null);

/// <summary>Factories for <see cref="CatalogResult{T}"/>.</summary>
public static class CatalogResult
{
    public static CatalogResult<T> Ok<T>(T value) => new(CatalogOutcome.Ok, value);

    public static CatalogResult<T> Created<T>(T value) => new(CatalogOutcome.Created, value);

    public static CatalogResult<T> NotFound<T>() => new(CatalogOutcome.NotFound);

    public static CatalogResult<T> Invalid<T>(IDictionary<string, string[]> errors) => new(CatalogOutcome.Invalid, Errors: errors);

    public static CatalogResult<T> Invalid<T>(string field, string message) => Invalid<T>(new Dictionary<string, string[]> { [field] = [message] });

    /// <summary>The stored version differs from the one the editor loaded (T9, proposed).</summary>
    public static CatalogResult<T> Conflict<T>(long currentVersion) => new(CatalogOutcome.Conflict, CurrentVersion: currentVersion);
}

/// <summary>The selected tenant's profile and market pack, which drive catalog rules (ADR-19).</summary>
public sealed record CatalogProfile(TenantProfile Tenant, MarketPack Pack);

/// <summary>Loads <see cref="CatalogProfile"/> through the Tenancy contract (PostgreSQL is the source of truth).</summary>
public sealed class CatalogProfileProvider(ITenancyApi tenancy)
{
    public async Task<CatalogProfile> GetAsync(CancellationToken ct)
    {
        var profile = await tenancy.GetCurrentTenantProfileAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The selected tenant has no profile.");
        var pack = MarketPacks.Find(profile.MarketPack)
            ?? throw new InvalidOperationException($"Unknown market pack '{profile.MarketPack}'.");
        return new CatalogProfile(profile, pack);
    }
}
