using Amazon.DynamoDBv2.Model;
using MenuX.Audit.Contracts;
using MenuX.Catalog.Domain;
using MenuX.Catalog.Infrastructure;
using MenuX.Infrastructure.Tenancy;
using MenuX.Media.Contracts;

namespace MenuX.Catalog.Application;

/// <summary>
/// Item workflows (FR-CAT-01…09): validate against the tenant's languages, currency and market pack,
/// check modifier-group references, save through the store with optimistic concurrency, record audit
/// events. Items are archived and restored, never hard-deleted (FR-CAT-01).
/// </summary>
public sealed class CatalogItemService(CatalogStore store, CatalogProfileProvider profiles, ITenantContext tenant, IAuditLog audit, IMediaApi media)
{
    public Task<CatalogItem?> GetAsync(Guid itemId, CancellationToken ct) => store.GetItemAsync(itemId, ct);

    /// <summary>Items by status, sorted by F6-normalized name. Throws <see cref="InvalidCursorException"/> for a foreign or tampered cursor.</summary>
    public Task<(IReadOnlyList<CatalogItem> Items, string? Cursor)> ListAsync(string status, int limit, string? cursor, CancellationToken ct) =>
        store.ListItemsAsync(status, limit, cursor, ct);

    /// <summary>C9: items whose name in any language contains <paramref name="foldedQuery"/> (already F6-folded).</summary>
    public Task<(IReadOnlyList<CatalogItem> Items, string? Cursor)> SearchAsync(
        string status, string foldedQuery, int limit, int examineCap, string? cursor, CancellationToken ct) =>
        store.SearchItemsAsync(status, foldedQuery, limit, examineCap, cursor, ct);

    public async Task<CatalogResult<CatalogItem>> CreateAsync(ItemRequest request, CancellationToken ct)
    {
        var profile = await profiles.GetAsync(ct).ConfigureAwait(false);
        var validator = new CatalogValidator(profile.Tenant);
        var content = validator.Item(request);
        if (content is not null)
        {
            await CheckGroupsAsync(content.ModifierGroupIds, validator, ct).ConfigureAwait(false);
            await CheckImageAsync(content.ImageAssetId, validator, ct).ConfigureAwait(false);
        }

        if (content is null || !validator.IsValid)
        {
            return CatalogResult.Invalid<CatalogItem>(validator.Errors);
        }

        var now = DateTimeOffset.UtcNow;
        var item = Apply(new CatalogItem
        {
            Id = Guid.CreateVersion7(),
            Name = content.Name,
            Description = content.Description,
            Variants = [],
            ModifierGroupIds = [],
            Allergens = [],
            Dietary = [],
            Status = CatalogStatus.Active,
            Version = 1,
            CreatedAt = now,
            CreatedBy = tenant.UserId,
            UpdatedAt = now,
            UpdatedBy = tenant.UserId,
        }, content);
        await store.CreateItemAsync(item, profile.Tenant.DefaultLanguage, CatalogStore.ItemChanged(item), ct).ConfigureAwait(false);
        await audit.RecordAsync(new AuditEntry("catalog.item.created", "catalog_item", item.Id.ToString()), ct).ConfigureAwait(false);
        return CatalogResult.Created<CatalogItem>(item);
    }

    /// <summary>Full replace of the content; <c>request.Version</c> must be the version the editor loaded.</summary>
    public async Task<CatalogResult<CatalogItem>> ReplaceAsync(Guid itemId, ItemRequest request, CancellationToken ct)
    {
        var existing = await store.GetItemAsync(itemId, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return CatalogResult.NotFound<CatalogItem>();
        }

        var profile = await profiles.GetAsync(ct).ConfigureAwait(false);
        var validator = new CatalogValidator(profile.Tenant);
        var content = validator.Item(request);
        if (request?.Version is null)
        {
            validator.Error("version", "The version you loaded is required.");
        }

        if (content is not null)
        {
            // Only newly added references are checked; existing ones stay valid (e.g. a group archived later).
            await CheckGroupsAsync([.. content.ModifierGroupIds.Except(existing.ModifierGroupIds)], validator, ct).ConfigureAwait(false);

            // Same for the image: only a new or changed image is checked, so an item whose image was
            // deleted in Media can still be saved unchanged, cleared (null) or given a new image.
            if (content.ImageAssetId != existing.ImageAssetId)
            {
                await CheckImageAsync(content.ImageAssetId, validator, ct).ConfigureAwait(false);
            }
        }

        if (content is null || !validator.IsValid)
        {
            return CatalogResult.Invalid<CatalogItem>(validator.Errors);
        }

        return await SaveAsync(existing, Apply(existing, content), request!.Version!.Value, profile, "catalog.item.updated", ct).ConfigureAwait(false);
    }

    public async Task<CatalogResult<CatalogItem>> SetStatusAsync(Guid itemId, long? expectedVersion, string status, CancellationToken ct)
    {
        var existing = await store.GetItemAsync(itemId, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return CatalogResult.NotFound<CatalogItem>();
        }

        if (expectedVersion is not long expected)
        {
            return CatalogResult.Invalid<CatalogItem>("version", "The version you loaded is required.");
        }

        if (expected == existing.Version && existing.Status == status)
        {
            return CatalogResult.Ok<CatalogItem>(existing); // already in that state: nothing to change
        }

        var profile = await profiles.GetAsync(ct).ConfigureAwait(false);
        var action = status == CatalogStatus.Archived ? "catalog.item.archived" : "catalog.item.restored";
        return await SaveAsync(existing, existing with { Status = status }, expected, profile, action, ct).ConfigureAwait(false);
    }

    private async Task<CatalogResult<CatalogItem>> SaveAsync(
        CatalogItem existing, CatalogItem changed, long expected, CatalogProfile profile, string auditAction, CancellationToken ct)
    {
        if (expected != existing.Version)
        {
            return CatalogResult.Conflict<CatalogItem>(existing.Version);
        }

        var item = changed with { Version = expected + 1, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = tenant.UserId };
        try
        {
            // Archive/restore → ItemArchived; content changes (status unchanged) → ItemChanged.
            var change = item.Status != existing.Status ? CatalogStore.ItemArchived(item) : CatalogStore.ItemChanged(item);
            await store.ReplaceItemAsync(item, profile.Tenant.DefaultLanguage, expected, change, ct).ConfigureAwait(false);
        }
        catch (TransactionCanceledException)
        {
            // Someone saved between our read and our write (or the item is gone).
            return await store.GetItemAsync(item.Id, ct).ConfigureAwait(false) is { } current
                ? CatalogResult.Conflict<CatalogItem>(current.Version)
                : CatalogResult.NotFound<CatalogItem>();
        }

        await audit.RecordAsync(new AuditEntry(auditAction, "catalog_item", item.Id.ToString()), ct).ConfigureAwait(false);
        return CatalogResult.Ok<CatalogItem>(item);
    }

    private async Task CheckGroupsAsync(IReadOnlyCollection<Guid> groupIds, CatalogValidator validator, CancellationToken ct)
    {
        var missing = await store.MissingGroupsAsync(groupIds, ct).ConfigureAwait(false);
        if (missing.Count > 0)
        {
            validator.Error("modifierGroupIds", $"Unknown modifier group(s): {string.Join(", ", missing)}.");
        }
    }

    /// <summary>The image must be this tenant's and processed successfully (ready) when it is attached.</summary>
    private async Task CheckImageAsync(Guid? imageAssetId, CatalogValidator validator, CancellationToken ct)
    {
        if (imageAssetId is not Guid id)
        {
            return;
        }

        if ((await media.UnavailableImagesAsync([id], ct).ConfigureAwait(false)).Count > 0)
        {
            validator.Error("imageAssetId", "The image isn't available: it doesn't exist, is still being processed, or was rejected.");
        }
    }

    private static CatalogItem Apply(CatalogItem item, ItemContent content) => item with
    {
        Name = content.Name,
        Description = content.Description,
        Price = content.Price,
        Variants = content.Variants,
        ModifierGroupIds = content.ModifierGroupIds,
        Allergens = content.Allergens,
        Dietary = content.Dietary,
        ContainsPork = content.ContainsPork,
        ContainsAlcohol = content.ContainsAlcohol,
        HalalStatus = content.HalalStatus,
        Calories = content.Calories,
        ImageAssetId = content.ImageAssetId,
    };
}
