namespace MenuX.Publishing.Domain;

/// <summary>
/// Which published versions the cleanup may touch (D5-5, D8-10). Pure. A version is cleaned up only if it is <b>all</b> of:
/// not live, not one of the latest <see cref="KeepLatest"/>, and older than the age a Super Admin set. Its file is removed
/// <see cref="Grace"/> later, and only if no kept version has the same content.
/// </summary>
public static class VersionRetention
{
    public const int KeepLatest = 10;

    /// <summary>Lowest age a Super Admin can set (D8-10); the database checks it too.</summary>
    public const int MinAgeMonths = 3;

    /// <summary>[A] Highest age.</summary>
    public const int MaxAgeMonths = 60;

    /// <summary>Guests with an open page or a cached manifest can still load the file (D5-5).</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromDays(7);

    /// <summary>Versions that only their age still protects.</summary>
    public static IReadOnlyList<PublishedVersion> Unprotected(IReadOnlyList<PublishedVersion> versions, PublicationPointer? current) =>
        [.. versions.OrderByDescending(v => v.PublishNumber).Skip(KeepLatest)
            .Where(v => v.PurgedAt is null && v.PublishNumber != current?.PublishNumber)];

    /// <summary>Versions to clean up now.</summary>
    public static IReadOnlyList<PublishedVersion> Expired(
        IReadOnlyList<PublishedVersion> versions, PublicationPointer? current, int ageMonths, DateTimeOffset now) =>
        [.. Unprotected(versions, current).Where(v => IsOlderThan(v, ageMonths, now))];

    public static bool IsOlderThan(PublishedVersion version, int ageMonths, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version.PublishedAt < now.AddMonths(-Math.Max(ageMonths, MinAgeMonths));
    }

    /// <summary>
    /// Cleaned-up versions whose file can go: the grace period is over, and neither <c>CURRENT</c> nor a kept version has the
    /// same file (a restored or republished version shares it).
    /// </summary>
    public static IReadOnlyList<PublishedVersion> Removable(IReadOnlyList<PublishedVersion> versions, PublicationPointer? current, DateTimeOffset now)
    {
        var kept = KeptKeys(versions, current);
        return [.. versions.Where(v => v.PurgedAt <= now - Grace && !v.SnapshotRemoved && !kept.Contains(v.SnapshotKey))];
    }

    /// <summary>The files of what is live and of every version that can be restored.</summary>
    public static IReadOnlySet<string> KeptKeys(IReadOnlyList<PublishedVersion> versions, PublicationPointer? current)
    {
        var keys = versions.Where(v => v.PurgedAt is null).Select(v => v.SnapshotKey).ToHashSet(StringComparer.Ordinal);
        if (current is not null)
        {
            keys.Add(current.SnapshotKey);
        }

        return keys;
    }
}
