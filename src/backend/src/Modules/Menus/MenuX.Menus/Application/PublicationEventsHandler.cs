using MenuX.Infrastructure.Messaging;
using MenuX.Menus.Infrastructure;
using MenuX.Publishing.Contracts;
using Microsoft.Extensions.Logging;

namespace MenuX.Menus.Application;

/// <summary>
/// Applies Publishing's outcomes to the menu header's "unpublished changes" flag (D5-2, D5-10, D5-15; doc 04
/// §4.1). Publishing never writes the Menus table; this handler is the Menus side of that boundary.
/// <list type="bullet">
/// <item>PUBLISH commit and UNCHANGED: <see cref="MenuStore.ClearUnpublishedAsync"/>, the only path that sets
/// the flag to false — only if no source change happened since <c>sourceChangeSeq</c> and no newer
/// publication was applied.</item>
/// <item>ROLLBACK and UNPUBLISH commits: <see cref="MenuStore.MarkPublicationChangedAsync"/> — flag true, only if
/// their <c>pointerRevision</c> is newer. They never clear it.</item>
/// <item>Duplicate- and order-safe without an inbox: every update is conditional and idempotent. A failed
/// condition is the expected outcome, not an error. Missing menus are never re-created.</item>
/// </list>
/// </summary>
public sealed partial class PublicationEventsHandler(MenuStore store, ILogger<PublicationEventsHandler> logger) : IMessageHandler
{
    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        switch (message.Type)
        {
            case PublishingEvents.MenuPublicationCommitted:
                var committed = message.Read<MenuPublicationCommittedEvent>();
                if (committed.PublicationType == PublicationTypes.Publish)
                {
                    var s = committed.SourceChangeSeq
                        ?? throw new InvalidOperationException($"Message {message.MessageId}: a PUBLISH commit without sourceChangeSeq.");
                    await ClearAsync(message, committed.MenuId, s, committed.PointerRevision, cancellationToken).ConfigureAwait(false);
                }
                else if (committed.PublicationType is PublicationTypes.Rollback or PublicationTypes.Unpublish)
                {
                    var applied = await store.MarkPublicationChangedAsync(committed.MenuId, committed.PointerRevision, cancellationToken).ConfigureAwait(false);
                    LogMarked(logger, message.MessageId, committed.PublicationType, committed.MenuId, committed.PointerRevision, applied);
                }
                else
                {
                    throw new InvalidOperationException($"Message {message.MessageId}: unknown publication type '{committed.PublicationType}'.");
                }

                break;
            case PublishingEvents.MenuPublishUnchanged:
                var unchanged = message.Read<MenuPublishUnchangedEvent>();
                await ClearAsync(message, unchanged.MenuId, unchanged.SourceChangeSeq, unchanged.PointerRevision, cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new InvalidOperationException($"Unexpected message type {message.Type}.");
        }
    }

    private async Task ClearAsync(InboundMessage message, Guid menuId, long sourceChangeSeq, long pointerRevision, CancellationToken ct)
    {
        var cleared = await store.ClearUnpublishedAsync(menuId, sourceChangeSeq, pointerRevision, ct).ConfigureAwait(false);
        LogCleared(logger, message.MessageId, message.Type, menuId, sourceChangeSeq, pointerRevision, cleared);
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "{MessageId} {MessageType}: menu {MenuId} at changeSeq {SourceChangeSeq}, revision {PointerRevision}: flag cleared = {Cleared} (false = changed since, newer publication, or no menu)")]
    private static partial void LogCleared(ILogger logger, Guid messageId, string messageType, Guid menuId, long sourceChangeSeq, long pointerRevision, bool cleared);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "{MessageId} {PublicationType}: menu {MenuId} at revision {PointerRevision}: flag set = {Applied} (false = not newer, or no menu)")]
    private static partial void LogMarked(ILogger logger, Guid messageId, string publicationType, Guid menuId, long pointerRevision, bool applied);
}
