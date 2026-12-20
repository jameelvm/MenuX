namespace MenuX.Publishing.Contracts;

/// <summary>What Publishing offers other modules about a menu's publication (doc 05 §3), within the current tenant.</summary>
public interface IMenuPublicationApi
{
    /// <summary>
    /// Asks to archive a menu whose draft is at <paramref name="draftVersion"/> (D6-6): a live menu and a menu with an
    /// active publish, rollback or unpublish job can't be archived. <see cref="MenuArchiveDecision.Allowed"/> also
    /// closes the menu for publish and rollback requests that read this draft version or an older one, in the same
    /// transaction as the check. The caller must then archive conditionally on exactly this version: of the archive and
    /// a concurrent request, one is refused. Every later draft change (the archive itself, a restore, an edit) has a
    /// newer version and is open again. If the caller dies in between, the menu stays an unarchived draft that can't be
    /// published until it is archived again or changed.
    /// </summary>
    Task<MenuArchiveDecision> TryCloseForArchiveAsync(Guid menuId, long draftVersion, CancellationToken cancellationToken = default);
}

public enum MenuArchiveDecision
{
    Allowed,

    /// <summary>The menu is live: it must be unpublished first.</summary>
    Live,

    /// <summary>A publish, rollback or unpublish job is active.</summary>
    JobActive,

    /// <summary>Concurrent writes kept colliding; nothing was written. Try again.</summary>
    Busy,
}
