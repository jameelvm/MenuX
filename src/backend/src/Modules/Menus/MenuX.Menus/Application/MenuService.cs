using Amazon.DynamoDBv2.Model;
using MenuX.Audit.Contracts;
using MenuX.Catalog.Contracts;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Tenancy;
using MenuX.Infrastructure.Web;
using MenuX.Menus.Domain;
using MenuX.Menus.Infrastructure;
using MenuX.Publishing.Contracts;
using MenuX.Tenancy.Contracts;

namespace MenuX.Menus.Application;

/// <summary>
/// Menu authoring workflows (FR-MENU-01, 02, 05, 06, 09; D4-1…D4-6). Every draft change is one DynamoDB
/// transaction that checks and increments <c>META.version</c> (menu-level optimistic locking, M3), updates
/// the header (<c>draftVersion</c> mirror, <c>hasUnpublishedChanges</c>) and writes the changed entries.
/// Header edits (name, locations, schedule, status) bump META too, so the publish snapshot check covers
/// them (PUB-4). A stale <c>draftVersion</c> returns a conflict with the current version (T9, D4-3).
/// </summary>
public sealed class MenuService(
    MenuStore store, MenuProfileProvider profiles, ITenantContext tenant, IAuditLog audit, ICatalogApi catalog, ITenancyApi tenancy,
    IMenuPublicationApi publication)
{
    public async Task<IReadOnlyList<MenuHeader>> ListAsync(string status, CancellationToken ct)
    {
        var profile = await profiles.GetAsync(ct).ConfigureAwait(false);
        var menus = await store.ListAsync(ct).ConfigureAwait(false);
        return [.. menus.Where(m => m.Status == status)
            .OrderBy(m => m.Name.GetValueOrDefault(profile.DefaultLanguage) ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(m => m.Id)];
    }

    public Task<MenuDraft?> GetAsync(Guid menuId, CancellationToken ct) => store.GetDraftAsync(menuId, ct);

    /// <summary>
    /// Where a catalog item is placed (item editor, "On these menus"): every menu and section of the current
    /// tenant that holds the item, archived menus included. The item index (GSI1) finds the menus; each
    /// draft is then read strongly consistently, so a placement removed a moment ago isn't listed. [D] A
    /// placement added a moment ago may appear only after the index catches up.
    /// </summary>
    public async Task<IReadOnlyList<(MenuHeader Menu, MenuSection Section, Placement Placement)>> PlacementsOfItemAsync(
        Guid itemId, CancellationToken ct)
    {
        var profile = await profiles.GetAsync(ct).ConfigureAwait(false);
        var result = new List<(MenuHeader, MenuSection, Placement)>();
        foreach (var menuId in await store.MenusUsingItemsAsync([itemId], ct).ConfigureAwait(false))
        {
            if (await store.GetDraftAsync(menuId, ct).ConfigureAwait(false) is not { } draft)
            {
                continue;
            }

            foreach (var section in draft.OrderedSections)
            {
                if (draft.ItemsOf(section.Id).FirstOrDefault(p => p.ItemId == itemId) is { } placement)
                {
                    result.Add((draft.Header, section, placement));
                }
            }
        }

        return [.. result
            .OrderBy(r => r.Item1.Status == MenuStatus.Archived)
            .ThenBy(r => r.Item1.Name.GetValueOrDefault(profile.DefaultLanguage) ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.Item1.Id)];
    }

    /// <summary>
    /// A new menu has no locations, so it is tenant-wide: a location-limited member gets 403 before any
    /// validation (D5-8, product owner 2026-12-12).
    /// </summary>
    public async Task<MenuResult<MenuDraft>> CreateAsync(MenuRequest request, CancellationToken ct)
    {
        if (tenant.LocationScope is not null)
        {
            return MenuResult.Forbidden<MenuDraft>();
        }

        var validator = new MenuValidator(await profiles.GetAsync(ct).ConfigureAwait(false));
        var name = validator.Text(request?.Name, "name", required: true, MenuValidator.MaxNameLength);
        var description = validator.Text(request?.Description, "description", required: false, MenuValidator.MaxDescriptionLength);
        if (!validator.IsValid)
        {
            return MenuResult.Invalid<MenuDraft>(validator.Errors);
        }

        var now = DateTimeOffset.UtcNow;
        var header = new MenuHeader
        {
            Id = Guid.CreateVersion7(),
            Name = name!,
            Description = description!,
            Status = MenuStatus.Draft,
            LocationIds = [],
            HasUnpublishedChanges = true, // never published
            DraftVersion = 1,
            CreatedAt = now,
            CreatedBy = tenant.UserId,
            UpdatedAt = now,
            UpdatedBy = tenant.UserId,
        };
        await store.CommitAsync(store.CreateMenu(header), ct).ConfigureAwait(false);
        await audit.RecordAsync(new AuditEntry("menu.created", "menu", header.Id.ToString()), ct).ConfigureAwait(false);
        return MenuResult.Created(new MenuDraft(header, 1, [], []));
    }

    // ---------------------------------------------------------------- header changes

    public Task<MenuResult<MenuDraft>> UpdateHeaderAsync(Guid menuId, MenuRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.updated", (draft, v, _) =>
        {
            var name = v.Text(request?.Name, "name", required: true, MenuValidator.MaxNameLength);
            var description = v.Text(request?.Description, "description", required: false, MenuValidator.MaxDescriptionLength);
            return Task.FromResult(v.IsValid ? Change.Of(draft.Header with { Name = name!, Description = description! }) : null);
        }, ct);

    /// <summary>
    /// FR-MENU-05: assignment takes effect at the next publish. At most 90 locations (F4). D5-8: a
    /// location-limited member needs both the current and the requested set within their scope (the requested
    /// set is checked before validation, so 403 comes before 400; an empty set is tenant-wide). Every requested
    /// location must belong to the tenant, whatever the member's scope.
    /// </summary>
    public Task<MenuResult<MenuDraft>> SetLocationsAsync(Guid menuId, MenuLocationsRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.locations_changed", async (draft, v, _) =>
        {
            var ids = v.Locations(request?.LocationIds);
            if (ids is null)
            {
                return null;
            }

            if (ids.Count > 0 && !await tenancy.LocationsBelongToTenantAsync(ids, ct).ConfigureAwait(false))
            {
                v.Error("locationIds", "Unknown location(s).");
                return null;
            }

            var added = ids.Except(draft.Header.LocationIds).ToList();
            var removed = draft.Header.LocationIds.Except(ids).ToList();
            if (added.Count + removed.Count > MenuValidator.MaxItemsPerChange)
            {
                v.Error("locationIds", $"Change at most {MenuValidator.MaxItemsPerChange} location assignments at once.");
                return null;
            }

            return Change.Of(
                draft.Header with { LocationIds = ids },
                [.. added.Select(l => store.AssignLocation(menuId, l)), .. removed.Select(l => store.UnassignLocation(menuId, l))]);
        }, ct, authorize: () => tenant.CanAccessAllLocations(request?.LocationIds ?? []));

    /// <summary>FR-MENU-06 with the D4-6 rules; <c>null</c> clears the schedule (always available).</summary>
    public Task<MenuResult<MenuDraft>> SetScheduleAsync(Guid menuId, MenuScheduleRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.schedule_changed", (draft, v, _) =>
        {
            var schedule = v.Schedule(request?.Schedule);
            return Task.FromResult(v.IsValid ? Change.Of(draft.Header with { Schedule = schedule }) : null);
        }, ct);

    /// <summary>FR-MENU-13: an approved design in its newest version, or <c>null</c> for the standard look (MB-5, MB-7).</summary>
    public Task<MenuResult<MenuDraft>> SetDesignAsync(Guid menuId, MenuDesignRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.design_changed", (draft, v, _) =>
        {
            var design = request?.Design is { } chosen ? MenuDesigns.Choose(
                chosen.Template, chosen.Options, chosen.Typography, draft.Header.Design?.Template, v.Error) : null;
            return Task.FromResult(v.IsValid ? Change.Of(draft.Header with { Design = design }) : null);
        }, ct);

    /// <summary>
    /// Archives or restores a menu. A live menu, or one with an active publishing job, can't be archived (D6-6): right
    /// before the write, Publishing checks this and closes the draft version for new publish and rollback requests.
    /// </summary>
    public Task<MenuResult<MenuDraft>> SetStatusAsync(Guid menuId, long? draftVersion, string status, CancellationToken ct) =>
        ChangeAsync(menuId, draftVersion, status == MenuStatus.Archived ? "menu.archived" : "menu.restored",
            (draft, _, _) => Task.FromResult<Change?>(draft.Header.Status == status ? Change.Nothing : Change.Of(draft.Header with { Status = status })),
            ct, allowArchived: true, beforeCommit: status == MenuStatus.Archived ? version => CloseForArchiveAsync(menuId, version, ct) : null);

    private async Task<MenuOutcome?> CloseForArchiveAsync(Guid menuId, long draftVersion, CancellationToken ct) =>
        await publication.TryCloseForArchiveAsync(menuId, draftVersion, ct).ConfigureAwait(false) switch
        {
            MenuArchiveDecision.Allowed => null,
            MenuArchiveDecision.Live => MenuOutcome.Live,
            MenuArchiveDecision.JobActive => MenuOutcome.PublishingInProgress,
            _ => MenuOutcome.Unavailable,
        };

    // ---------------------------------------------------------------- sections

    public Task<MenuResult<MenuDraft>> AddSectionAsync(Guid menuId, SectionRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.section.added", (draft, v, _) =>
        {
            var name = v.Text(request?.Name, "name", required: true, MenuValidator.MaxNameLength);
            var description = v.Text(request?.Description, "description", required: false, MenuValidator.MaxDescriptionLength);
            var rank = RankFor([.. draft.OrderedSections.Select(s => (s.Id, s.Rank))], request?.AfterSectionId, request?.First ?? false, "afterSectionId", v);
            if (!v.IsValid)
            {
                return Task.FromResult<Change?>(null);
            }

            var section = new MenuSection(Guid.CreateVersion7(), name!, description!, request?.Hidden ?? false, rank!);
            return Task.FromResult<Change?>(Change.Of(draft.Header, [store.CreateSection(menuId, section)]));
        }, ct);

    public Task<MenuResult<MenuDraft>> UpdateSectionAsync(Guid menuId, Guid sectionId, SectionRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.section.updated", (draft, v, _) =>
        {
            if (draft.Sections.FirstOrDefault(s => s.Id == sectionId) is not { } section)
            {
                return Task.FromResult<Change?>(Change.Missing);
            }

            var name = v.Text(request?.Name, "name", required: true, MenuValidator.MaxNameLength);
            var description = v.Text(request?.Description, "description", required: false, MenuValidator.MaxDescriptionLength);
            return Task.FromResult(v.IsValid
                ? Change.Of(draft.Header, [store.UpdateSection(menuId, section with { Name = name!, Description = description!, Hidden = request?.Hidden ?? section.Hidden })])
                : null);
        }, ct);

    /// <summary>Removes the section and its placements (the catalog items stay in the catalog).</summary>
    public Task<MenuResult<MenuDraft>> RemoveSectionAsync(Guid menuId, Guid sectionId, long? draftVersion, CancellationToken ct) =>
        ChangeAsync(menuId, draftVersion, "menu.section.removed", (draft, v, _) =>
        {
            if (draft.Sections.All(s => s.Id != sectionId))
            {
                return Task.FromResult<Change?>(Change.Missing);
            }

            var items = draft.ItemsOf(sectionId).ToList();
            if (items.Count + 1 > MenuValidator.MaxItemsPerChange)
            {
                v.Error("section", $"Remove items first: a section with more than {MenuValidator.MaxItemsPerChange - 1} items can't be removed in one step.");
                return Task.FromResult<Change?>(null);
            }

            return Task.FromResult<Change?>(Change.Of(draft.Header,
                [store.DeleteSection(menuId, sectionId), .. items.Select(p => store.DeletePlacement(menuId, sectionId, p.ItemId))]));
        }, ct);

    /// <summary>M4: only the moved section's rank changes.</summary>
    public Task<MenuResult<MenuDraft>> MoveSectionAsync(Guid menuId, Guid sectionId, MoveSectionRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.section.moved", (draft, v, _) =>
        {
            if (draft.Sections.FirstOrDefault(s => s.Id == sectionId) is not { } section)
            {
                return Task.FromResult<Change?>(Change.Missing);
            }

            if (request?.AfterSectionId == sectionId)
            {
                v.Error("afterSectionId", "A section can't be moved after itself.");
                return Task.FromResult<Change?>(null);
            }

            var others = draft.OrderedSections.Where(s => s.Id != sectionId).Select(s => (s.Id, s.Rank)).ToList();
            var rank = RankFor(others, request?.AfterSectionId, first: request?.AfterSectionId is null, "afterSectionId", v);
            return Task.FromResult(v.IsValid ? Change.Of(draft.Header, [store.UpdateSection(menuId, section with { Rank = rank! })]) : null);
        }, ct);

    // ---------------------------------------------------------------- placements

    public Task<MenuResult<MenuDraft>> AddPlacementAsync(Guid menuId, Guid sectionId, PlacementRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.item.added", async (draft, v, _) =>
        {
            if (draft.Sections.All(s => s.Id != sectionId))
            {
                return Change.Missing;
            }

            if (request?.ItemId is not Guid itemId || itemId == Guid.Empty)
            {
                v.Error("itemId", "Required.");
                return null;
            }

            var siblings = draft.ItemsOf(sectionId).ToList();
            if (siblings.Any(p => p.ItemId == itemId))
            {
                v.Error("itemId", "This item is already in this section.");
                return null;
            }

            var price = v.Price(request.PriceOverride, "priceOverride");
            var rank = RankFor([.. siblings.Select(p => (p.ItemId, p.Rank))], request.AfterItemId, request.First ?? false, "afterItemId", v);
            if (!v.IsValid)
            {
                return null;
            }

            if ((await catalog.UnavailableItemsAsync([itemId], ct).ConfigureAwait(false)).Count > 0)
            {
                v.Error("itemId", "The item isn't available: it doesn't exist or is archived.");
                return null;
            }

            if (await RefusePriceOnSizesAsync(itemId, price, v, ct).ConfigureAwait(false))
            {
                return null;
            }

            var placement = new Placement(sectionId, itemId, rank!, price, request.Hidden ?? false, SoldOut: false);
            return Change.Of(draft.Header, [store.CreatePlacement(menuId, placement)]);
        }, ct);

    public Task<MenuResult<MenuDraft>> UpdatePlacementAsync(Guid menuId, Guid sectionId, Guid itemId, PlacementSettingsRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.item.updated", async (draft, v, _) =>
        {
            if (Find(draft, sectionId, itemId) is not { } placement)
            {
                return Change.Missing;
            }

            // An existing conflict (sizes were added to the item later) may be saved unchanged, e.g. to hide the item;
            // the publish check refuses it once guests would see it (D7-8).
            var price = v.Price(request?.PriceOverride, "priceOverride");
            if (!v.IsValid || (price != placement.PriceOverride && await RefusePriceOnSizesAsync(itemId, price, v, ct).ConfigureAwait(false)))
            {
                return null;
            }

            return Change.Of(draft.Header, [store.UpdatePlacement(menuId, placement with { PriceOverride = price, Hidden = request?.Hidden ?? placement.Hidden })]);
        }, ct);

    /// <summary>D7-8: each size has its own price, so a menu price on an item with sizes is never created. True if refused.</summary>
    private async Task<bool> RefusePriceOnSizesAsync(Guid itemId, MenuPrice? price, MenuValidator v, CancellationToken ct)
    {
        if (price is null
            || (await catalog.GetItemsForPublishAsync([itemId], ct).ConfigureAwait(false)).All(i => i.Variants.Count == 0))
        {
            return false;
        }

        v.Error("priceOverride", "This item has sizes with their own prices, so it can't have a menu price.");
        return true;
    }

    public Task<MenuResult<MenuDraft>> RemovePlacementAsync(Guid menuId, Guid sectionId, Guid itemId, long? draftVersion, CancellationToken ct) =>
        ChangeAsync(menuId, draftVersion, "menu.item.removed", (draft, _, _) =>
            Task.FromResult<Change?>(Find(draft, sectionId, itemId) is null
                ? Change.Missing
                : Change.Of(draft.Header, [store.DeletePlacement(menuId, sectionId, itemId)])), ct);

    /// <summary>M4: within a section only the rank changes; to another section the placement is re-created there with its settings.</summary>
    public Task<MenuResult<MenuDraft>> MovePlacementAsync(Guid menuId, Guid sectionId, Guid itemId, MovePlacementRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.item.moved", (draft, v, _) =>
        {
            if (Find(draft, sectionId, itemId) is not { } placement)
            {
                return Task.FromResult<Change?>(Change.Missing);
            }

            var target = request?.ToSectionId ?? sectionId;
            if (draft.Sections.All(s => s.Id != target))
            {
                v.Error("toSectionId", "Unknown section.");
                return Task.FromResult<Change?>(null);
            }

            if (target != sectionId && Find(draft, target, itemId) is not null)
            {
                v.Error("toSectionId", "This item is already in that section.");
                return Task.FromResult<Change?>(null);
            }

            if (request?.AfterItemId == itemId)
            {
                v.Error("afterItemId", "An item can't be moved after itself.");
                return Task.FromResult<Change?>(null);
            }

            var others = draft.ItemsOf(target).Where(p => p.ItemId != itemId).Select(p => (p.ItemId, p.Rank)).ToList();
            var rank = RankFor(others, request?.AfterItemId, first: request?.AfterItemId is null, "afterItemId", v);
            if (!v.IsValid)
            {
                return Task.FromResult<Change?>(null);
            }

            var moved = placement with { SectionId = target, Rank = rank! };
            return Task.FromResult<Change?>(target == sectionId
                ? Change.Of(draft.Header, [store.UpdatePlacement(menuId, moved)])
                : Change.Of(draft.Header, [store.DeletePlacement(menuId, sectionId, itemId), store.CreatePlacement(menuId, moved)]));
        }, ct);

    /// <summary>
    /// D4-1: the sold-out flag reaches guests at the next publish (real-time sold-out is phase 2). Location
    /// scope is checked by the change pipeline, as for every menu change (D5-8).
    /// </summary>
    public Task<MenuResult<MenuDraft>> SetSoldOutAsync(Guid menuId, Guid sectionId, Guid itemId, SoldOutRequest request, CancellationToken ct) =>
        ChangeAsync(menuId, request?.DraftVersion, "menu.item.sold_out_changed", (draft, v, _) =>
        {
            if (Find(draft, sectionId, itemId) is not { } placement)
            {
                return Task.FromResult<Change?>(Change.Missing);
            }

            if (request?.SoldOut is not bool soldOut)
            {
                v.Error("soldOut", "Required.");
                return Task.FromResult<Change?>(null);
            }

            return Task.FromResult<Change?>(placement.SoldOut == soldOut
                ? Change.Nothing
                : Change.Of(draft.Header, [store.UpdatePlacement(menuId, placement with { SoldOut = soldOut })]));
        }, ct);

    // ---------------------------------------------------------------- the change pipeline

    /// <summary>
    /// Every menu change. Answer order (D5-8, product owner 2026-12-12): 404 menu not found → 403 outside the
    /// member's location scope (the menu's current locations, then <paramref name="authorize"/> for the
    /// requested state) → 400 invalid request (a missing section or item is 404 here, after the scope check) →
    /// 409 stale <c>draftVersion</c> → <paramref name="beforeCommit"/>'s refusal for the version about to be changed.
    /// Nothing is written and nothing audited unless every check passes.
    /// </summary>
    private async Task<MenuResult<MenuDraft>> ChangeAsync(
        Guid menuId, long? draftVersion, string auditAction, Func<MenuDraft, MenuValidator, TenantProfile, Task<Change?>> plan, CancellationToken ct,
        bool allowArchived = false, Func<bool>? authorize = null, Func<long, Task<MenuOutcome?>>? beforeCommit = null)
    {
        // R1 (D5-16): a transient transaction conflict (the catalog or publication handler writing the header at
        // the same moment) is not an editor conflict. Retry the whole change with a fresh read; then 503.
        for (var attempt = 1; attempt <= MaxCommitAttempts; attempt++)
        {
            var result = await TryChangeAsync(menuId, draftVersion, auditAction, plan, allowArchived, authorize, beforeCommit, ct).ConfigureAwait(false);
            if (result is not null)
            {
                return result;
            }
        }

        return MenuResult.Unavailable<MenuDraft>();
    }

    /// <summary>Attempts of a draft change before it reports <see cref="MenuOutcome.Unavailable"/> (R1, D5-16).</summary>
    internal const int MaxCommitAttempts = 3;

    /// <summary>One attempt of <see cref="ChangeAsync"/>; null = transient conflict, try again with a fresh read.</summary>
    private async Task<MenuResult<MenuDraft>?> TryChangeAsync(
        Guid menuId, long? draftVersion, string auditAction, Func<MenuDraft, MenuValidator, TenantProfile, Task<Change?>> plan,
        bool allowArchived, Func<bool>? authorize, Func<long, Task<MenuOutcome?>>? beforeCommit, CancellationToken ct)
    {
        var draft = await store.GetDraftAsync(menuId, ct).ConfigureAwait(false);
        if (draft is null)
        {
            return MenuResult.NotFound<MenuDraft>();
        }

        if (!tenant.CanAccessAllLocations(draft.Header.LocationIds) || authorize?.Invoke() == false)
        {
            return MenuResult.Forbidden<MenuDraft>();
        }

        var profile = await profiles.GetAsync(ct).ConfigureAwait(false);
        var validator = new MenuValidator(profile);
        var expected = validator.DraftVersion(draftVersion);
        if (!allowArchived && draft.Header.Status == MenuStatus.Archived)
        {
            validator.Error("menu", "Archived menus can't be edited; restore the menu first.");
        }

        var change = validator.IsValid ? await plan(draft, validator, profile).ConfigureAwait(false) : null;
        if (change is { IsMissing: true })
        {
            return MenuResult.NotFound<MenuDraft>();
        }

        if (change is null || !validator.IsValid)
        {
            return MenuResult.Invalid<MenuDraft>(validator.Errors);
        }

        if (expected != draft.Version)
        {
            return MenuResult.Conflict<MenuDraft>(draft.Version);
        }

        if (change.IsNothing)
        {
            return MenuResult.Ok(draft); // already in that state
        }

        if (beforeCommit is not null && await beforeCommit(draft.Version).ConfigureAwait(false) is { } refused)
        {
            return MenuResult.Refused<MenuDraft>(refused);
        }

        var now = DateTimeOffset.UtcNow;
        var header = change.Header! with
        {
            HasUnpublishedChanges = true,
            DraftVersion = draft.Version + 1,
            UpdatedAt = now,
            UpdatedBy = tenant.UserId,
        };
        try
        {
            await store.CommitAsync([store.BumpMeta(menuId, draft.Version, now), store.UpdateHeader(header), .. change.Writes], ct).ConfigureAwait(false);
        }
        catch (TransactionCanceledException e)
        {
            var reasons = e.CancellationReasons ?? [];
            if (reasons.Any(r => r.Code == "ConditionalCheckFailed"))
            {
                // Only a real META mismatch is an editor conflict (409); a menu that's gone is 404.
                var current = await store.GetDraftAsync(menuId, ct).ConfigureAwait(false);
                if (current is null)
                {
                    return MenuResult.NotFound<MenuDraft>();
                }

                if (current.Version != draft.Version)
                {
                    return MenuResult.Conflict<MenuDraft>(current.Version);
                }

                return null; // META unchanged: nothing to report to the editor; retry with a fresh read
            }

            if (reasons.Any(r => r.Code == "TransactionConflict"))
            {
                return null;
            }

            throw;
        }

        await audit.RecordAsync(new AuditEntry(auditAction, "menu", menuId.ToString()), ct).ConfigureAwait(false);
        return MenuResult.Ok((await store.GetDraftAsync(menuId, ct).ConfigureAwait(false))!);
    }

    private static Placement? Find(MenuDraft draft, Guid sectionId, Guid itemId) =>
        draft.Placements.FirstOrDefault(p => p.SectionId == sectionId && p.ItemId == itemId);

    /// <summary>The rank for an entry placed first, after <paramref name="afterId"/>, or (by default) last.</summary>
    private static string? RankFor(IReadOnlyList<(Guid Id, string Rank)> ordered, Guid? afterId, bool first, string field, MenuValidator v)
    {
        if (first)
        {
            return FractionalRank.Between(null, ordered.Count > 0 ? ordered[0].Rank : null);
        }

        if (afterId is not Guid after)
        {
            return FractionalRank.Between(ordered.Count > 0 ? ordered[^1].Rank : null, null);
        }

        var index = ordered.ToList().FindIndex(o => o.Id == after);
        if (index < 0)
        {
            v.Error(field, "Unknown entry to place after.");
            return null;
        }

        return FractionalRank.Between(ordered[index].Rank, index + 1 < ordered.Count ? ordered[index + 1].Rank : null);
    }

    /// <summary>What a workflow wants to write, or why it can't.</summary>
    private sealed record Change(MenuHeader? Header, IReadOnlyList<DynamoWrite> Writes, bool IsMissing = false, bool IsNothing = false)
    {
        public static Change Missing { get; } = new(null, [], IsMissing: true);

        public static Change Nothing { get; } = new(null, [], IsNothing: true);

        public static Change Of(MenuHeader header, IReadOnlyList<DynamoWrite>? writes = null) => new(header, writes ?? []);
    }
}
