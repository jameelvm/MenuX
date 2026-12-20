using MenuX.Publishing.Contracts;
using MenuX.Publishing.Infrastructure;

namespace MenuX.Publishing.Application;

/// <summary>Publishing's public API for other modules (doc 05 §3), within the current tenant.</summary>
internal sealed class MenuPublicationApi(PublishingStore store) : IMenuPublicationApi
{
    public Task<MenuArchiveDecision> TryCloseForArchiveAsync(Guid menuId, long draftVersion, CancellationToken cancellationToken = default) =>
        store.TryCloseForArchiveAsync(menuId, draftVersion, cancellationToken);
}
