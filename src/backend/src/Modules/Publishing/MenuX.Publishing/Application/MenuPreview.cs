using System.Text.Json;
using MenuX.Catalog.Contracts;
using MenuX.Infrastructure.Tenancy;
using MenuX.Media.Contracts;
using MenuX.Menus.Contracts;
using MenuX.Publishing.Domain;
using MenuX.Tenancy.Contracts;

namespace MenuX.Publishing.Application;

public enum MenuPreviewOutcome
{
    Ok,
    NotFound,

    /// <summary>The design isn't on the approved list.</summary>
    UnknownDesign,

    /// <summary>The draft kept changing while it was read; try again.</summary>
    Unavailable,
}

/// <summary>
/// The files a guest's browser would read if the draft were published now, plus what would block that publish.
/// <see cref="SnapshotKey"/> is the name the manifest uses for the snapshot; no such file exists.
/// </summary>
public sealed record MenuPreviewFiles(string SnapshotKey, JsonElement Manifest, JsonElement Snapshot, IReadOnlyList<PublishError> Problems);

/// <summary>
/// The draft as guests would see it (FR-MENU-08; MB-8), made by the same <see cref="SnapshotBuilder"/> and
/// <see cref="ManifestDocument"/> as a publish, for the guest app in the admin's preview frame. Only reads: nothing is
/// stored, no job is created and nothing becomes public.
/// </summary>
public sealed class MenuPreview(
    IMenuPublishSourceApi menus, ICatalogApi catalog, IMediaApi media, ITenancyApi tenancy, ITenantContext tenant)
{
    /// <summary>The design to show instead of the draft's own; a null template shows the standard look.</summary>
    public sealed record DesignChoice(string? Template, IReadOnlyDictionary<string, string> Options, string? Typography);

    public async Task<(MenuPreviewOutcome Outcome, MenuPreviewFiles? Files)> BuildAsync(Guid menuId, DesignChoice? choice, CancellationToken ct)
    {
        var read = await menus.ReadForPublishAsync(menuId, ct).ConfigureAwait(false);
        if (read.Outcome != MenuPublishSourceOutcome.Found)
        {
            return (read.Outcome == MenuPublishSourceOutcome.NotFound ? MenuPreviewOutcome.NotFound : MenuPreviewOutcome.Unavailable, null);
        }

        var source = read.Source!;
        if (choice is not null)
        {
            var design = choice.Template is null ? null : menus.ResolveDesign(choice.Template, choice.Options, choice.Typography);
            if (design is null && choice.Template is not null)
            {
                return (MenuPreviewOutcome.UnknownDesign, null);
            }

            source = source with { Design = design };
        }

        var items = await catalog.GetItemsForPublishAsync([.. source.Placements.Select(p => p.ItemId).Distinct()], ct).ConfigureAwait(false);
        var images = await media.GetReadyImagesAsync([.. items.Where(i => i.ImageAssetId is not null).Select(i => i.ImageAssetId!.Value).Distinct()], ct)
            .ConfigureAwait(false);
        var (content, problems) = SnapshotBuilder.Preview(source, items, images);
        var key = $"preview/{menuId:D}.json";
        var manifest = ManifestDocument.Render(0, await LocationAsync(source, ct).ConfigureAwait(false), [new PublicationPointer(
            menuId, PointerStatuses.Live, 0, 0, key, string.Empty, source.DraftVersion, source.SourceChangeSeq, source.DraftVersion,
            source.LocationIds, SnapshotBuilder.ScheduleJson(source.Schedule), DateTimeOffset.UnixEpoch, Guid.Empty, Guid.Empty, Name: source.Name)]);
        return (MenuPreviewOutcome.Ok, new MenuPreviewFiles(key, Json(manifest), Json(content), problems));
    }

    /// <summary>
    /// [D] The menu's first active location gives the name, tax note and time zone; without one, the business alone. A
    /// suspended business still sees its menu here: the preview is for staff.
    /// </summary>
    private async Task<PublicLocationState> LocationAsync(MenuPublishSource source, CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("The preview needs a tenant context.");
        var active = new TenantStatusSnapshot(tenantId, TenantStatuses.Active, 0);
        var locations = await tenancy.ListPublicLocationStatesAsync(tenantId, ct).ConfigureAwait(false);
        var found = locations.Where(l => source.LocationIds.Contains(l.LocationId)).OrderBy(l => l.LocationId)
            .Select(l => l.State).FirstOrDefault(s => s.LocationStatus == "active");
        if (found is not null)
        {
            return found with { Tenant = active };
        }

        var profile = await tenancy.GetCurrentTenantProfileAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The selected tenant has no profile.");
        return new PublicLocationState(
            active, profile.MarketPack, profile.DefaultLanguage, profile.SupportedLanguages, "active", null,
            await tenancy.GetBusinessNameAsync(tenantId, ct).ConfigureAwait(false) ?? string.Empty, null, LocationPriceDisplay.None);
    }

    private static JsonElement Json(byte[] content) => JsonSerializer.Deserialize<JsonElement>(content);
}
