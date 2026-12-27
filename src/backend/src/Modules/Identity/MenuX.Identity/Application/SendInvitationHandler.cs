using MenuX.Identity.Infrastructure;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Tenancy;
using MenuX.Notifications.Contracts;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MenuX.Identity.Application;

/// <summary>Asks for one invitation email. Identifiers only: the worker makes the link's code when it sends.</summary>
internal sealed record SendInvitationTask(Guid InvitationId, int SendNumber);

/// <summary>
/// Sends an invitation email (D8-8; queue <c>notifications</c>). It stores the hash of a new code, sends the link, then
/// marks the invitation as sent; no database transaction stays open while the mail server answers. Idempotent: a task for
/// an invitation that was answered, cancelled, sent again or already sent does nothing. If the answer of the mail server
/// is lost, the retry sends a second email, and only its newer link works.
/// </summary>
internal sealed partial class SendInvitationHandler(
    NpgsqlDataSource dataSource, ITenancyApi tenancy, IInvitationEmails emails, ILogger<SendInvitationHandler> logger) : IMessageHandler
{
    public const string MessageType = "identity.send_invitation";

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var task = message.Read<SendInvitationTask>();
        var tenantId = message.TenantId ?? throw new InvalidOperationException($"Invitation task {message.MessageId} has no tenant.");
        var (token, hash) = InvitationToken.Create();
        if (await PrepareAsync(tenantId, task, hash, cancellationToken).ConfigureAwait(false) is not { } email)
        {
            LogNothingToSend(logger, task.InvitationId);
            return;
        }

        var business = await tenancy.GetBusinessNameAsync(tenantId, cancellationToken).ConfigureAwait(false) ?? string.Empty;
        await emails.SendAsync(new InvitationEmail(email.To, business, email.RoleKey, email.InvitedBy, token), cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(tenantId, task, "sent_at = now()", null, cancellationToken).ConfigureAwait(false);
        LogSent(logger, task.InvitationId);
    }

    private async Task<Prepared?> PrepareAsync(Guid tenantId, SendInvitationTask task, byte[] hash, CancellationToken ct) =>
        await ExecuteAsync(tenantId, task, "token_hash = @h", hash, ct).ConfigureAwait(false);

    private async Task<Prepared?> ExecuteAsync(Guid tenantId, SendInvitationTask task, string change, byte[]? hash, CancellationToken ct)
    {
        var (connection, transaction) = await TenantSession.BeginAsync(dataSource, new TenantContextValues(tenantId, null), ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        await using (transaction.ConfigureAwait(false))
        {
            Prepared? prepared = null;
#pragma warning disable CA2100 // The assignment is one of the two constants above; values are parameters.
            await using (var command = new NpgsqlCommand($"""
                UPDATE identity.invitations i SET {change}, updated_at = now()
                FROM identity.roles r
                WHERE r.id = i.role_id AND i.tenant_id = @t AND i.id = @i AND i.status = 'pending'
                  AND i.send_number = @n AND i.sent_at IS NULL AND i.expires_at > now()
                RETURNING i.email::text, r.key, (SELECT u.display_name FROM identity.users u WHERE u.id = i.invited_by)
                """, connection, transaction))
#pragma warning restore CA2100
            {
                command.Parameters.AddWithValue("t", tenantId);
                command.Parameters.AddWithValue("i", task.InvitationId);
                command.Parameters.AddWithValue("n", task.SendNumber);
                if (hash is not null)
                {
                    command.Parameters.AddWithValue("h", hash);
                }

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    prepared = new Prepared(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
                }
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return prepared;
        }
    }

    private sealed record Prepared(string To, string RoleKey, string? InvitedBy);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invitation {InvitationId} sent")]
    private static partial void LogSent(ILogger logger, Guid invitationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invitation {InvitationId}: nothing to send (answered, replaced, expired or already sent)")]
    private static partial void LogNothingToSend(ILogger logger, Guid invitationId);
}
