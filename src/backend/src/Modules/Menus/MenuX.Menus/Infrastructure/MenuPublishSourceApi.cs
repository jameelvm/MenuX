using MenuX.Menus.Contracts;
using MenuX.Menus.Domain;

namespace MenuX.Menus.Infrastructure;

/// <summary><see cref="IMenuPublishSourceApi"/> over <see cref="MenuStore.ReadPublishSourceAsync"/> (D5-16).</summary>
internal sealed class MenuPublishSourceApi(MenuStore store) : IMenuPublishSourceApi
{
    public async Task<MenuPublishSourceResult> ReadForPublishAsync(Guid menuId, CancellationToken cancellationToken = default)
    {
        var read = await store.ReadPublishSourceAsync(menuId, cancellationToken).ConfigureAwait(false);
        return read.Outcome switch
        {
            PublishReadOutcome.Found => new MenuPublishSourceResult(MenuPublishSourceOutcome.Found, ToContract(read.Draft!)),
            PublishReadOutcome.NotFound => new MenuPublishSourceResult(MenuPublishSourceOutcome.NotFound, null),
            _ => new MenuPublishSourceResult(MenuPublishSourceOutcome.Unstable, null),
        };
    }

    public async Task<MenuPublishHeaderResult> ReadHeaderForPublishAsync(Guid menuId, CancellationToken cancellationToken = default)
    {
        var (outcome, version, header) = await store.ReadPublishHeaderAsync(menuId, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            PublishReadOutcome.Found => new MenuPublishHeaderResult(
                MenuPublishSourceOutcome.Found, new MenuPublishHeader(header!.Id, version, header.Status, header.LocationIds)),
            PublishReadOutcome.NotFound => new MenuPublishHeaderResult(MenuPublishSourceOutcome.NotFound, null),
            _ => new MenuPublishHeaderResult(MenuPublishSourceOutcome.Unstable, null),
        };
    }

    public async Task<IReadOnlyList<Guid>> ListMenuIdsAsync(CancellationToken cancellationToken = default) =>
        [.. (await store.ListAsync(cancellationToken).ConfigureAwait(false)).Select(h => h.Id)];

    public MenuPublishDesign? ResolveDesign(string templateKey, IReadOnlyDictionary<string, string> options, string? typography) =>
        // Only a preview: it may also show a withdrawn design, which the menu may still have.
        MenuDesigns.Choose(templateKey, options, typography, templateKey, (_, _) => { }) is { } design ? ToContract(design) : null;

    private static MenuPublishDesign ToContract(MenuDesign design)
    {
        var template = MenuDesigns.Of(design);
        var fonts = design.Typography is { } t ? MenuTypographies.Of(t) : null;
        return new MenuPublishDesign(
            template.Key, template.Version, template.Kind, design.Options, template.ColorsOf(design),
            fonts is null ? null : new MenuPublishTypography(fonts.Key, fonts.Version, fonts.IsOwn));
    }

    private static MenuPublishSource ToContract(MenuDraft draft)
    {
        var h = draft.Header;
        return new MenuPublishSource(
            h.Id, draft.Version, h.ChangeSeq, h.Status, h.Name, h.Description, h.LocationIds,
            h.Schedule is { } s
                ? new MenuPublishSchedule(
                    [.. s.Weekly.Select(w => new MenuPublishWeeklyWindow(w.Day, w.Start, w.End))],
                    [.. s.DateOverrides.Select(o => new MenuPublishDateOverride(o.From, o.To, o.Closed,
                        [.. o.Windows.Select(w => new MenuPublishTimeWindow(w.Start, w.End))]))])
                : null,
            [.. draft.OrderedSections.Select(x => new MenuPublishSection(x.Id, x.Name, x.Description, x.Hidden, x.Rank))],
            [.. draft.Placements
                .OrderBy(p => p.SectionId).ThenBy(p => p.Rank, StringComparer.Ordinal)
                .Select(p => new MenuPublishPlacement(
                    p.SectionId, p.ItemId, p.Rank,
                    p.PriceOverride is { } price ? new MenuPublishPrice(price.Amount, price.Currency) : null,
                    p.Hidden, p.SoldOut))],
            h.Design is { } design ? ToContract(design) : null);
    }
}
