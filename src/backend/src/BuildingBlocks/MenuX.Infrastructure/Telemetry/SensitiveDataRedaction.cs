using System.Diagnostics;
using System.Text.RegularExpressions;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace MenuX.Infrastructure.Telemetry;

/// <summary>
/// Last line of defence before export (doc 09: no personal data or secrets in logs). The first line is the
/// code itself: log messages carry identifiers only, request/response bodies and headers are never
/// recorded, query strings are redacted by the instrumentation, and database spans keep the SQL text
/// without parameter values. This layer additionally masks values under sensitive keys and anything that
/// looks like an email address, a bearer token or a JWT.
/// </summary>
public static partial class SensitiveData
{
    public const string Redacted = "[redacted]";

    private static readonly string[] SensitiveKeyParts =
    [
        "password", "passwd", "secret", "token", "authorization", "cookie", "credential", "apikey", "api_key",
        "email", "connection_string", "connectionstring", "xsrf", "antiforgery", "session",
    ];

    public static bool IsSensitiveKey(string key) =>
        SensitiveKeyParts.Any(part => key.Contains(part, StringComparison.OrdinalIgnoreCase));

    /// <summary>Masks emails, bearer tokens and JWTs inside free text.</summary>
    public static string Scrub(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
        {
            return value;
        }

        var result = Jwt().Replace(value, Redacted);
        result = Bearer().Replace(result, "Bearer " + Redacted);
        return Email().Replace(result, Redacted);
    }

    public static object? RedactValue(string key, object? value) =>
        IsSensitiveKey(key) && value is not null ? Redacted : value is string s ? Scrub(s) : value;

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*", RegexOptions.CultureInvariant)]
    private static partial Regex Jwt();
}

/// <summary>Redacts span tags (all sources: ASP.NET Core, HttpClient, Npgsql, MenuX) when a span ends.</summary>
public sealed class SensitiveDataActivityProcessor : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        ArgumentNullException.ThrowIfNull(data);
        List<KeyValuePair<string, object?>>? changes = null;
        foreach (var tag in data.TagObjects)
        {
            var redacted = SensitiveData.RedactValue(tag.Key, tag.Value);
            if (!Equals(redacted, tag.Value))
            {
                (changes ??= []).Add(new(tag.Key, redacted));
            }
        }

        foreach (var change in changes ?? [])
        {
            data.SetTag(change.Key, change.Value);
        }

        if (data.StatusDescription is { Length: > 0 } description)
        {
            var scrubbed = SensitiveData.Scrub(description);
            if (!string.Equals(scrubbed, description, StringComparison.Ordinal))
            {
                data.SetStatus(data.Status, scrubbed);
            }
        }
    }
}

/// <summary>Redacts log attributes and the formatted message before export.</summary>
public sealed class SensitiveDataLogProcessor : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Attributes is { Count: > 0 } attributes)
        {
            data.Attributes = [.. attributes.Select(a => new KeyValuePair<string, object?>(a.Key, SensitiveData.RedactValue(a.Key, a.Value)))];
        }

        if (data.FormattedMessage is { } message)
        {
            data.FormattedMessage = SensitiveData.Scrub(message);
        }

        if (data.Body is { } body)
        {
            data.Body = SensitiveData.Scrub(body);
        }
    }
}
