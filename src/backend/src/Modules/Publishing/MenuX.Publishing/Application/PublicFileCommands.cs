using System.Globalization;
using MenuX.Infrastructure.Hosting;
using MenuX.Publishing.Infrastructure;

namespace MenuX.Publishing.Application;

/// <summary>
/// <c>rebuild-public-files [--business &lt;id&gt;]</c> (slice 6d, D6-17): marks the public files for a rebuild; the running
/// worker's builder writes them. Exit code 0, or 1 if the one requested business was skipped.
/// </summary>
public sealed class RebuildPublicFilesCommand(PublicFilesRebuild rebuild) : IWorkerCommand
{
    public string Name => "rebuild-public-files";

    public string Description => "Marks every public menu file (or one business's) for a rebuild from the database.";

    public async Task<int> RunAsync(WorkerCommandArguments arguments, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(output);
        var result = await rebuild.RunAsync(arguments.BusinessId, cancellationToken).ConfigureAwait(false);
        if (result.SkippedBusiness is { } reason)
        {
            await output.WriteLineAsync($"Business {arguments.BusinessId} not rebuilt: {reason}.").ConfigureAwait(false);
            return 1;
        }

        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"Marked {result.Locations} location(s) of {result.Businesses} business(es) and {result.RouteFiles} QR/route file(s) for a rebuild; the running worker rebuilds them.")).ConfigureAwait(false);
        return 0;
    }
}

/// <summary>
/// <c>restore-snapshots [--business &lt;id&gt;]</c> (slice 6d, D6-16): restores missing live snapshots from S3 versions
/// that match their checksum. Exit code 0 if every live snapshot is present afterwards, 1 if any is lost.
/// </summary>
public sealed class RestoreSnapshotsCommand(SnapshotGuard guard) : IWorkerCommand
{
    public string Name => "restore-snapshots";

    public string Description => "Restores missing live menu snapshots from earlier S3 versions with the same checksum.";

    public async Task<int> RunAsync(WorkerCommandArguments arguments, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(output);
        var results = await guard.RestoreAsync(arguments.BusinessId, cancellationToken).ConfigureAwait(false);
        var lost = results.Where(r => r.Outcome == SnapshotRestore.NoMatchingVersion).ToList();
        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"Restored {results.Count - lost.Count} snapshot(s); {lost.Count} could not be restored.")).ConfigureAwait(false);
        foreach (var item in lost)
        {
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"  Lost: business {item.Snapshot.TenantId}, menu {item.Snapshot.MenuId}, version {item.Snapshot.PublishNumber}: republish this menu.")).ConfigureAwait(false);
        }

        return lost.Count == 0 ? 0 : 1;
    }
}
