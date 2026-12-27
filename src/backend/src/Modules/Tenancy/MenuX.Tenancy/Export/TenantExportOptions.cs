using System.Globalization;

namespace MenuX.Tenancy.Export;

/// <summary>Timings of a business's export (section <c>TenantExport</c>; D8-2, doc 07 §7.4).</summary>
public sealed class TenantExportOptions
{
    public const string Section = "TenantExport";

    /// <summary>How long a download link works.</summary>
    public TimeSpan LinkLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How long the file is kept; until then the owner can ask for a new link.</summary>
    public TimeSpan FileLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>[A] Limit for one run. Shorter than the lease, so two workers never prepare the same export.</summary>
    public TimeSpan TimeLimit { get; set; } = TimeSpan.FromMinutes(20);

    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>[A] Runs before the export is given up and the owner has to ask again.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>A task that wasn't started after this time is sent again (lost message).</summary>
    public TimeSpan RequeueAfter { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Wait after a failed run.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Local only: the dev proxy path the browser downloads through. Empty in AWS (directly from S3).</summary>
    public string DownloadBaseUrl { get; set; } = string.Empty;
}

/// <summary>The task message (identifiers only, ADR-18 §4).</summary>
public sealed record TenantExportTask(Guid ExportId);

/// <summary>Where the files are: a private bucket of their own (TI-11).</summary>
public static class TenantExportFiles
{
    public const string Bucket = "exports";

    public const string MessageType = "tenancy.export_tenant";

    public static string TenantPrefix(Guid tenantId) => $"t/{tenantId:D}/";

    /// <summary>Everything any run of this export stored.</summary>
    public static string ExportPrefix(Guid tenantId, Guid exportId) => $"{TenantPrefix(tenantId)}exports/{exportId:D}/";

    /// <summary>One key per run, so a run that lost its lease can remove its own file and never another run's.</summary>
    public static string Key(Guid tenantId, Guid exportId, int attempt) =>
        string.Create(CultureInfo.InvariantCulture, $"{ExportPrefix(tenantId, exportId)}{attempt}.zip");
}
