using MenuX.Tenancy.Contracts;

namespace MenuX.Menus.Application;

public enum MenuOutcome
{
    Ok,
    Created,
    NotFound,
    Invalid,
    Conflict,
    Forbidden,

    /// <summary>The change kept colliding with concurrent header writes (R1, D5-16); nothing was written. Try again.</summary>
    Unavailable,

    /// <summary>The menu is live, so it can't be archived (D6-6).</summary>
    Live,

    /// <summary>A publish, rollback or unpublish is running, so the menu can't be archived (D6-6).</summary>
    PublishingInProgress,
}

/// <summary>The result of a menu workflow, free of HTTP types; the endpoints map it to status codes (doc 05 §3a).</summary>
public sealed record MenuResult<T>(MenuOutcome Outcome, T? Value = default, IDictionary<string, string[]>? Errors = null, long? CurrentVersion = null);

/// <summary>Factories for <see cref="MenuResult{T}"/>.</summary>
public static class MenuResult
{
    public static MenuResult<T> Ok<T>(T value) => new(MenuOutcome.Ok, value);

    public static MenuResult<T> Created<T>(T value) => new(MenuOutcome.Created, value);

    public static MenuResult<T> NotFound<T>() => new(MenuOutcome.NotFound);

    public static MenuResult<T> Forbidden<T>() => new(MenuOutcome.Forbidden);

    public static MenuResult<T> Unavailable<T>() => new(MenuOutcome.Unavailable);

    public static MenuResult<T> Refused<T>(MenuOutcome outcome) => new(outcome);

    public static MenuResult<T> Invalid<T>(IDictionary<string, string[]> errors) => new(MenuOutcome.Invalid, Errors: errors);

    public static MenuResult<T> Invalid<T>(string field, string message) => Invalid<T>(new Dictionary<string, string[]> { [field] = [message] });

    /// <summary>The menu changed since the editor loaded it (T9, approved 2026-12-06, D4-3).</summary>
    public static MenuResult<T> Conflict<T>(long currentVersion) => new(MenuOutcome.Conflict, CurrentVersion: currentVersion);
}

/// <summary>Loads the selected tenant's profile through the Tenancy contract (languages, currency).</summary>
public sealed class MenuProfileProvider(ITenancyApi tenancy)
{
    public async Task<TenantProfile> GetAsync(CancellationToken ct) =>
        await tenancy.GetCurrentTenantProfileAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The selected tenant has no profile.");
}
