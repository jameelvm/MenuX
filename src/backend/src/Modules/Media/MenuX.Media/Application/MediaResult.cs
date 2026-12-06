namespace MenuX.Media.Application;

public enum MediaOutcome
{
    Ok,
    Created,
    Accepted,
    Deleted,
    NotFound,
    Invalid,
    Conflict,
    QuotaExceeded,
}

/// <summary>A workflow result the endpoints map to HTTP (doc 05 §3a: no HTTP types in workflows).</summary>
public sealed record MediaResult<T>(MediaOutcome Outcome, T? Value = default, IDictionary<string, string[]>? Errors = null, string? Code = null);

public static class MediaResult
{
    public static MediaResult<T> Ok<T>(T value) => new(MediaOutcome.Ok, value);

    public static MediaResult<T> Created<T>(T value) => new(MediaOutcome.Created, value);

    public static MediaResult<T> Accepted<T>(T value) => new(MediaOutcome.Accepted, value);

    public static MediaResult<T> Deleted<T>() => new(MediaOutcome.Deleted);

    public static MediaResult<T> NotFound<T>() => new(MediaOutcome.NotFound);

    public static MediaResult<T> Invalid<T>(string field, string message) =>
        new(MediaOutcome.Invalid, Errors: new Dictionary<string, string[]> { [field] = [message] });

    public static MediaResult<T> Conflict<T>(string code) => new(MediaOutcome.Conflict, Code: code);

    public static MediaResult<T> QuotaExceeded<T>() => new(MediaOutcome.QuotaExceeded, Code: "storage_limit_reached");
}
