using Amazon.Runtime;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.Menus.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MenuX.Menus.Application;

/// <summary>Catalog coverage check settings, section <c>Menus:CatalogCoverage</c> (D5-20).</summary>
public sealed class CatalogCoverageOptions
{
    public const string Section = "Menus:CatalogCoverage";

    /// <summary>When the second lookup runs after the first (product owner, 2026-12-19). At most 900.</summary>
    public int DelaySeconds { get; set; } = 60;

    /// <summary>[A] Pause before a check that used up its receives on transient faults starts again.</summary>
    public int RenewalDelaySeconds { get; set; } = 900;

    /// <summary>[A] New starts after transient faults (about a day) before the message may go to the DLQ.</summary>
    public int MaxRenewals { get; set; } = 96;
}

/// <summary>
/// The second lookup for one catalog event (D5-20): the changed items, and for every menu the first lookup did not
/// mark its <c>changeSeq</c>, read before that lookup. Identifiers and counters only.
/// </summary>
public sealed record CatalogCoverageMessage(IReadOnlyCollection<Guid> ItemIds, IReadOnlyDictionary<Guid, long> Menus, int Renewals = 0);

/// <summary>
/// The catalog event consumer (F3, D5-2, D5-20): <see cref="CatalogChangeHandler"/> marks the menus the index shows
/// at once; then, because GSI1 is eventually consistent, a <see cref="CatalogCoverageMessage"/> covers every menu it
/// did not mark. The event is acknowledged only after that message was sent, so the check can't be lost.
/// </summary>
public sealed class CatalogEventsHandler(
    CatalogChangeHandler firstLookup, MenuStore store, IDelayedMessageSender sender, IOptions<CatalogCoverageOptions> options) : IMessageHandler
{
    /// <summary>Message type of the check, on the <c>events</c> queue.</summary>
    public const string MessageCoverageCheck = "menus.catalog_coverage_check";

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        // Before the lookup: an item placed after this read raises its menu's counter above the value kept here, so
        // the check leaves that menu alone (its publish reads the new catalog data anyway).
        var before = await store.ListAsync(cancellationToken).ConfigureAwait(false);
        var (items, marked) = await firstLookup.ApplyAsync(message, cancellationToken).ConfigureAwait(false);
        var open = before.Where(m => !marked.Contains(m.Id)).ToDictionary(m => m.Id, m => m.ChangeSeq);
        if (items.Count > 0 && open.Count > 0)
        {
            await sender.SendAsync(
                new OutboundMessage(QueueNames.Events, MessageCoverageCheck, message.TenantId, new CatalogCoverageMessage(items, open)),
                TimeSpan.FromSeconds(options.Value.DelaySeconds), cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// The second lookup (D5-20). It never uses the index: strongly consistent reads of each menu's own placements, so
/// success proves that no menu was missed, and anything else is retried.
/// <list type="bullet">
/// <item>A menu whose <c>changeSeq</c> moved since the event was first handled is safe: a publish that started before
/// that can't clear the flag, and a later one reads the new catalog data.</item>
/// <item>A menu whose <c>changeSeq</c> is the same and that places a changed item was missed: it is marked, conditional
/// on that value. A duplicate or repeated check therefore changes nothing.</item>
/// <item>Transient faults use SQS's back-off; after the last receive the check starts again as a new message (at most
/// <see cref="CatalogCoverageOptions.MaxRenewals"/> times), so an outage doesn't end it. Other errors reach the DLQ.</item>
/// <item>Runs for any tenant status: a suspended tenant may come back. Nothing for a tenant being or already deleted.</item>
/// </list>
/// </summary>
public sealed partial class CatalogCoverageHandler(
    MenuStore store, ITenancyApi tenancy, ITenantContext tenant, IDelayedMessageSender sender, IOptions<CatalogCoverageOptions> options,
    IOptions<SqsOptions> sqsOptions, ILogger<CatalogCoverageHandler> logger) : IMessageHandler
{
    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var check = message.Read<CatalogCoverageMessage>();
        try
        {
            await CheckAsync(message, check, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (IsTransient(e) && message.ReceiveCount >= sqsOptions.Value.MaxReceiveCount && check.Renewals < options.Value.MaxRenewals)
        {
            await sender.SendAsync(
                new OutboundMessage(message.Queue, message.Type, message.TenantId, check with { Renewals = check.Renewals + 1 }),
                TimeSpan.FromSeconds(options.Value.RenewalDelaySeconds), cancellationToken).ConfigureAwait(false);
            LogRenewed(logger, e, message.MessageId, check.Renewals + 1);
        }
    }

    private async Task CheckAsync(InboundMessage message, CatalogCoverageMessage check, CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("A catalog coverage check needs a tenant.");
        if (await tenancy.GetTenantStatusAsync(tenantId, ct).ConfigureAwait(false) is not { IsDeletingOrDeleted: false })
        {
            return;
        }

        var items = check.ItemIds.ToHashSet();
        var missed = 0;
        foreach (var (menuId, changeSeq) in check.Menus)
        {
            if (await store.GetHeaderAsync(menuId, ct).ConfigureAwait(false) is { } header && header.ChangeSeq == changeSeq
                && await store.PlacesAnyAsync(menuId, items, ct).ConfigureAwait(false)
                && await store.MarkMissedCatalogChangeAsync(menuId, changeSeq, ct).ConfigureAwait(false))
            {
                missed++;
                LogMissed(logger, message.MessageId, menuId);
            }
        }

        LogChecked(logger, message.MessageId, check.Menus.Count, missed);
    }

    private static bool IsTransient(Exception e) =>
        e is AmazonServiceException or AmazonClientException or System.Data.Common.DbException or TimeoutException or HttpRequestException or IOException;

    [LoggerMessage(Level = LogLevel.Information, Message = "Catalog coverage check {MessageId}: {Menus} menu(s) checked, {Missed} missed by the index")]
    private static partial void LogChecked(ILogger logger, Guid messageId, int menus, int missed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Catalog coverage check {MessageId}: menu {MenuId} was missed by the index and is now flagged")]
    private static partial void LogMissed(ILogger logger, Guid messageId, Guid menuId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Catalog coverage check {MessageId} kept failing; started again as a new message ({Renewal})")]
    private static partial void LogRenewed(ILogger logger, Exception exception, Guid messageId, int renewal);
}
