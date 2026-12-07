using MenuX.Catalog.Contracts;
using MenuX.Infrastructure.Messaging;
using MenuX.Menus.Infrastructure;
using Microsoft.Extensions.Logging;

namespace MenuX.Menus.Application;

/// <summary>
/// Consumes the catalog change events (F3, approved 2026-12-06): every existing menu that places an
/// affected item gets <c>hasUnpublishedChanges = true</c>. For <c>ModifierGroupChanged</c> the affected
/// items are the ones that reference the group now (<see cref="ICatalogApi"/>).
/// <list type="bullet">
/// <item>Duplicate- and order-safe: it only ever sets a flag to true and reads current state, so no inbox is needed.</item>
/// <item>Never creates menu records: the header update requires the header to exist.</item>
/// <item>Events for non-active tenants are dropped by the consumer before this runs (ADR-18 §8).</item>
/// <item>Published menus never change: the flag only tells editors to republish. Clearing it at publish
/// without losing a concurrent change is week 5 (ADR-10; doc 10 §12.2 item 4).</item>
/// </list>
/// </summary>
public sealed partial class CatalogChangeHandler(MenuStore store, ICatalogApi catalog, ILogger<CatalogChangeHandler> logger) : IMessageHandler
{
    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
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
        var flagged = 0;
        foreach (var menuId in menus)
        {
            if (await store.MarkUnpublishedAsync(menuId, cancellationToken).ConfigureAwait(false))
            {
                flagged++;
            }
        }

        LogHandled(logger, message.Type, message.MessageId, items.Count, flagged);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{MessageType} {MessageId}: {Items} item(s) affected, {Menus} menu(s) flagged as having unpublished changes")]
    private static partial void LogHandled(ILogger logger, string messageType, Guid messageId, int items, int menus);
}
