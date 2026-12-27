using System.Net;

namespace MenuX.Notifications.Infrastructure;

/// <summary>
/// Email settings (section <c>Email</c>). Until the final AWS phase only a mail server on this machine is allowed (the
/// Mailpit test mailbox), so no local run can write to a real person (doc 10 §12.7, A11).
/// </summary>
public sealed class EmailOptions
{
    public const string Section = "Email";

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 1025;

    public string FromAddress { get; set; } = string.Empty;

    /// <summary>Public address of the admin app, for links, e.g. https://localhost:4200.</summary>
    public string AdminUrl { get; set; } = string.Empty;

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(20);

    internal void Validate()
    {
        if (!Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && !(IPAddress.TryParse(Host, out var ip) && IPAddress.IsLoopback(ip)))
        {
            throw new InvalidOperationException("Email:Host must be a mail server on this machine until the final AWS phase.");
        }

        if (!Uri.TryCreate(AdminUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(FromAddress))
        {
            throw new InvalidOperationException("Email:AdminUrl (https) and Email:FromAddress are required.");
        }
    }
}
