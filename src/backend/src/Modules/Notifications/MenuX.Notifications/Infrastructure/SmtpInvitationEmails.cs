using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MenuX.Notifications.Contracts;
using Microsoft.Extensions.Options;
using MimeKit;

namespace MenuX.Notifications.Infrastructure;

/// <summary>The mail server refused or didn't answer. Says why without the address, so it can be logged.</summary>
public sealed class EmailNotSentException : Exception
{
    public EmailNotSentException()
    {
    }

    public EmailNotSentException(string message)
        : base(message)
    {
    }

    public EmailNotSentException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Sends the invitation email over SMTP (MailKit); one connection per message.</summary>
public sealed class SmtpInvitationEmails(IOptions<EmailOptions> options) : IInvitationEmails
{
    public async Task SendAsync(InvitationEmail email, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(email);
        var settings = options.Value;
        settings.Validate();

        var (subject, text, html) = InvitationEmailContent.Build(email, settings.AdminUrl);
        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress("MenuX", settings.FromAddress));
        message.To.Add(new MailboxAddress(string.Empty, email.To));
        message.Subject = subject;
        message.Headers.Add("Auto-Submitted", "auto-generated");
        message.Body = new BodyBuilder { TextBody = text, HtmlBody = html }.ToMessageBody();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(settings.Timeout);
        try
        {
            using var client = new SmtpClient();
            await client.ConnectAsync(settings.Host, settings.Port, SecureSocketOptions.None, limit.Token).ConfigureAwait(false);
            await client.SendAsync(message, limit.Token).ConfigureAwait(false);

            // Accepted: a problem while saying goodbye must not send it a second time.
            try
            {
                await client.DisconnectAsync(quit: true, limit.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (IsMailFailure(e) && !cancellationToken.IsCancellationRequested)
            {
            }
        }
        catch (Exception e) when (IsMailFailure(e) && !cancellationToken.IsCancellationRequested)
        {
            // Without the original error: a mail server's answer can repeat the address.
            var status = e is SmtpCommandException command ? $", status {(int)command.StatusCode}" : string.Empty;
            throw new EmailNotSentException($"The mail server didn't accept the invitation email ({e.GetType().Name}{status}).");
        }
    }

    private static bool IsMailFailure(Exception e) =>
        e is OperationCanceledException or IOException or SocketException or CommandException or ProtocolException or AuthenticationException or ServiceNotConnectedException;
}
