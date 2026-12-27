namespace MenuX.Notifications.Contracts;

/// <summary>What the invitation email says (D8-8). <see cref="Token"/> is the secret code for the link.</summary>
public sealed record InvitationEmail(string To, string BusinessName, string RoleKey, string? InvitedBy, string Token)
{
    /// <summary>Never the address or the code, so neither can end up in a log by accident.</summary>
    public override string ToString() => nameof(InvitationEmail);
}

/// <summary>Sends invitation emails; worker only. Returns when the mail server accepted the message, throws otherwise.</summary>
public interface IInvitationEmails
{
    Task SendAsync(InvitationEmail email, CancellationToken cancellationToken = default);
}
