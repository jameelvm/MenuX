using Amazon.DynamoDBv2.Model;
using MenuX.Audit.Contracts;
using MenuX.Catalog.Domain;
using MenuX.Catalog.Infrastructure;
using MenuX.Infrastructure.Tenancy;

namespace MenuX.Catalog.Application;

/// <summary>Modifier-group workflows (FR-CAT-03): validate, save with optimistic concurrency, audit; archive/restore.</summary>
public sealed class ModifierGroupService(CatalogStore store, CatalogProfileProvider profiles, ITenantContext tenant, IAuditLog audit)
{
    public Task<ModifierGroup?> GetAsync(Guid groupId, CancellationToken ct) => store.GetGroupAsync(groupId, ct);

    /// <summary>Groups with the given status, sorted by F6-normalized default-language name.</summary>
    public async Task<IReadOnlyList<ModifierGroup>> ListAsync(string status, CancellationToken ct)
    {
        var profile = await profiles.GetAsync(ct).ConfigureAwait(false);
        var groups = await store.ListGroupsAsync(ct).ConfigureAwait(false);
        return [.. groups.Where(g => g.Status == status)
            .OrderBy(g => NameNormalizer.Normalize(g.Name.GetValueOrDefault(profile.Tenant.DefaultLanguage) ?? string.Empty), StringComparer.Ordinal)
            .ThenBy(g => g.Id)];
    }

    public async Task<CatalogResult<ModifierGroup>> CreateAsync(ModifierGroupRequest request, CancellationToken ct)
    {
        var profile = await profiles.GetAsync(ct).ConfigureAwait(false);
        var validator = new CatalogValidator(profile.Tenant);
        var content = validator.Group(request);
        if (content is null || !validator.IsValid)
        {
            return CatalogResult.Invalid<ModifierGroup>(validator.Errors);
        }

        var now = DateTimeOffset.UtcNow;
        var group = new ModifierGroup
        {
            Id = Guid.CreateVersion7(),
            Name = content.Name,
            Options = content.Options,
            MinSelections = content.MinSelections,
            MaxSelections = content.MaxSelections,
            Status = CatalogStatus.Active,
            Version = 1,
            CreatedAt = now,
            CreatedBy = tenant.UserId,
            UpdatedAt = now,
            UpdatedBy = tenant.UserId,
        };
        await store.CreateGroupAsync(group, ct).ConfigureAwait(false);
        await audit.RecordAsync(new AuditEntry("catalog.modifier_group.created", "modifier_group", group.Id.ToString()), ct).ConfigureAwait(false);
        return CatalogResult.Created<ModifierGroup>(group);
    }

    public async Task<CatalogResult<ModifierGroup>> ReplaceAsync(Guid groupId, ModifierGroupRequest request, CancellationToken ct)
    {
        var existing = await store.GetGroupAsync(groupId, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return CatalogResult.NotFound<ModifierGroup>();
        }

        var profile = await profiles.GetAsync(ct).ConfigureAwait(false);
        var validator = new CatalogValidator(profile.Tenant);
        var content = validator.Group(request);
        if (request?.Version is null)
        {
            validator.Error("version", "The version you loaded is required.");
        }

        if (content is null || !validator.IsValid)
        {
            return CatalogResult.Invalid<ModifierGroup>(validator.Errors);
        }

        var changed = existing with
        {
            Name = content.Name,
            Options = content.Options,
            MinSelections = content.MinSelections,
            MaxSelections = content.MaxSelections,
        };
        return await SaveAsync(existing, changed, request!.Version!.Value, "catalog.modifier_group.updated", ct).ConfigureAwait(false);
    }

    public async Task<CatalogResult<ModifierGroup>> SetStatusAsync(Guid groupId, long? expectedVersion, string status, CancellationToken ct)
    {
        var existing = await store.GetGroupAsync(groupId, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return CatalogResult.NotFound<ModifierGroup>();
        }

        if (expectedVersion is not long expected)
        {
            return CatalogResult.Invalid<ModifierGroup>("version", "The version you loaded is required.");
        }

        if (expected == existing.Version && existing.Status == status)
        {
            return CatalogResult.Ok<ModifierGroup>(existing);
        }

        var action = status == CatalogStatus.Archived ? "catalog.modifier_group.archived" : "catalog.modifier_group.restored";
        return await SaveAsync(existing, existing with { Status = status }, expected, action, ct).ConfigureAwait(false);
    }

    private async Task<CatalogResult<ModifierGroup>> SaveAsync(ModifierGroup existing, ModifierGroup changed, long expected, string auditAction, CancellationToken ct)
    {
        if (expected != existing.Version)
        {
            return CatalogResult.Conflict<ModifierGroup>(existing.Version);
        }

        var group = changed with { Version = expected + 1, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = tenant.UserId };
        try
        {
            await store.ReplaceGroupAsync(group, expected, ct).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            return await store.GetGroupAsync(group.Id, ct).ConfigureAwait(false) is { } current
                ? CatalogResult.Conflict<ModifierGroup>(current.Version)
                : CatalogResult.NotFound<ModifierGroup>();
        }

        await audit.RecordAsync(new AuditEntry(auditAction, "modifier_group", group.Id.ToString()), ct).ConfigureAwait(false);
        return CatalogResult.Ok<ModifierGroup>(group);
    }
}
