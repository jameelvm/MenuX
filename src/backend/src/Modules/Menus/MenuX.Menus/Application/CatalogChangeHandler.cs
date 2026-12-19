using MenuX.Catalog.Contracts;
using MenuX.Infrastructure.Messaging;
using MenuX.Menus.Infrastructure;
using Microsoft.Extensions.Logging;

namespace MenuX.Menus.Application;

/// <summary>
/// Consumes the catalog change events (F3, approved 2026-12-06): every existing menu that places an
/// affected item gets <c>hasUnpublishedChanges = true</c> and <c>ADD changeSeq 1</c> (D5-2). For
/// <c>ModifierGroupChanged</c> the affected items are the ones that reference the group now (<see cref="ICatalogApi"/>).
/// <list type="bullet">
/// <item>Order-safe and duplicate-tolerant without an inbox: it sets the flag to true and reads current state;
/// a duplicate (or a retry after a partial failure) adds 1 to <c>changeSeq</c> again, which only makes a
/// later clear fail — the safe side.</item>
/// <item>Never creates menu records: the header update requires the header to exist.</item>
/// <item>The index is eventually consistent, so this is only the first lookup: <see cref="CatalogEventsHandler"/> (the
/// registered consumer) runs it and schedules the check that finds missed menus (D5-20).</item>
/// <item>Events for non-active tenants are dropped by the consumer before this runs (ADR-18 §8).</item>
/// <item>Never touches <c>META</c> or <c>draftVersion</c>: a catalog change never causes an editor <c>409</c>.
/// Published menus never change; the flag is cleared only by <see cref="PublicationEventsHandler"/> (D5-2).</item>
/// </list>
/// </summary>
public sealed partial class CatalogChangeHandler(MenuStore store, ICatalogApi catalog, ILogger<CatalogChangeHandler> logger) : IMessageHandler
{
    public Task HandleAsync(InboundMessage message, CancellationToken cancellationToken) => ApplyAsync(message, cancellationToken);

    /// <summary>Marks the menus the index shows; returns the affected items and the menus marked.</summary>
    internal async Task<(IReadOnlyCollection<Guid> Items, IReadOnlySet<Guid> Marked)> ApplyAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        IReadOnlyCollection<Guid> items = message.Type switch
        {
            CatalogEvents.ItemChanged => [message.Read<ItemChangedEvent>().ItemId],
            CatalogEvents.ItemArchived => [message.Read<ItemArchivedEvent>().ItemId],
            CatalogEvents.ModifierGroupChanged => await catalog.ItemsUsingModifierGroupAsync(
                message.Read<ModifierGroupChangedEvent>().GroupId, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unexpected message type {message.Type}."),
        };

        var menus = items.Count == 0 ? new HashSet<Guid>() : await store.MenusUsingItemsAsync(items, cancellationToken).ConfigureAwait(false);
        var flagged = new HashSet<Guid>();
        foreach (var menuId in menus)
        {
            if (await store.MarkCatalogChangedAsync(menuId, cancellationToken).ConfigureAwait(false))
            {
                flagged.Add(menuId);
            }
        }

        LogHandled(logger, message.Type, message.MessageId, items.Count, flagged.Count);
        return (items, flagged);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{MessageType} {MessageId}: {Items} item(s) affected, {Menus} menu(s) flagged as having unpublished changes")]
    private static partial void LogHandled(ILogger logger, string messageType, Guid messageId, int items, int menus);
}
