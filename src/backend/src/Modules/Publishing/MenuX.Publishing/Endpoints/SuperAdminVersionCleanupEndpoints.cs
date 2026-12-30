using System.Globalization;
using MenuX.Audit.Contracts;
using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Web;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace MenuX.Publishing.Endpoints;

/// <summary>
/// The cleanup of old menu versions (slice 8e-7, D8-10): one age for all businesses, and on or off. The live version, the
/// latest ten and the lowest age can't be changed here. Every change is recorded with the old and the new values.
/// </summary>
public static class SuperAdminVersionCleanupEndpoints
{
    private const string TargetType = "platform_setting";
    private const string TargetId = "version_cleanup";
    private const int HistoryLength = 50;

    public static IEndpointRouteBuilder MapSuperAdminVersionCleanupEndpoints(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var cleanup = api.MapGroup("/platform/version-cleanup").WithTags("Super Admin").RequireSuperAdmin();
        cleanup.MapGet("/", GetAsync)
            .WithName("GetVersionCleanup").WithSummary("Super Admin: the cleanup settings, what each age would clean up, and who changed them")
            .Produces<VersionCleanupResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        cleanup.MapPut("/", SaveAsync)
            .WithName("SaveVersionCleanup").WithSummary("Super Admin: change the age or switch the cleanup on or off (send the version you loaded)")
            .Produces<VersionCleanupResponse>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        return api;
    }

    /// <summary><c>Counts</c>: per age, what is old enough and not protected, as counted at <c>CountedAt</c> (once a day).</summary>
    public sealed record VersionCleanupResponse(
        bool Enabled, int AgeMonths, long Version, int MinAgeMonths, int MaxAgeMonths, int KeepLatest, int GraceDays,
        DateTimeOffset? CountedAt, IReadOnlyList<VersionCleanupCount> Counts, IReadOnlyList<VersionCleanupChange> History);

    /// <summary><see cref="By"/> is null if the account no longer exists.</summary>
    public sealed record VersionCleanupChange(DateTimeOffset At, string? By, bool OldEnabled, bool NewEnabled, int OldAgeMonths, int NewAgeMonths);

    public sealed record SaveVersionCleanupRequest(bool? Enabled, int? AgeMonths, long? Version);

    private static async Task<IResult> GetAsync(
        VersionCleanupSettings settings, ISuperAdminAuditLog audit, IIdentityApi identity, HttpContext http, CancellationToken ct) =>
        await ResponseAsync(settings, audit, identity, http, ct);

    private static async Task<IResult> SaveAsync(
        SaveVersionCleanupRequest? request, VersionCleanupSettings settings, ISuperAdminAuditLog audit, IIdentityApi identity, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (request?.AgeMonths is not (>= VersionRetention.MinAgeMonths and <= VersionRetention.MaxAgeMonths))
        {
            errors["ageMonths"] = [$"Enter {VersionRetention.MinAgeMonths}–{VersionRetention.MaxAgeMonths} months."];
        }

        if (request?.Enabled is null)
        {
            errors["enabled"] = ["Required."];
        }

        if (request?.Version is null)
        {
            errors["version"] = ["Required: the version you loaded."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var (enabled, age, version) = (request!.Enabled!.Value, request.AgeMonths!.Value, request.Version!.Value);
        var before = await settings.ReadAsync(ct);
        if (before.Version != version)
        {
            return Conflict();
        }

        if ((before.Enabled, before.AgeMonths) != (enabled, age))
        {
            if (!await settings.TrySaveAsync(enabled, age, version, ct))
            {
                return Conflict();
            }

            // Same transaction as the change: never one without the other.
            await audit.RecordAsync(new AuditEntry("version_cleanup.changed", TargetType, TargetId, new Dictionary<string, string?>
            {
                ["oldEnabled"] = before.Enabled ? "true" : "false",
                ["newEnabled"] = enabled ? "true" : "false",
                ["oldAgeMonths"] = before.AgeMonths.ToString(CultureInfo.InvariantCulture),
                ["newAgeMonths"] = age.ToString(CultureInfo.InvariantCulture),
            }), ct);
        }

        return await ResponseAsync(settings, audit, identity, http, ct);
    }

    private static async Task<IResult> ResponseAsync(
        VersionCleanupSettings settings, ISuperAdminAuditLog audit, IIdentityApi identity, HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var state = await settings.ReadAsync(ct);
        var events = await audit.ListAsync(TargetType, TargetId, HistoryLength, ct);
        var names = await identity.GetNamesForSuperAdminAsync([.. events.Select(e => e.ActorId).Distinct()], ct);
        return Results.Ok(new VersionCleanupResponse(
            state.Enabled, state.AgeMonths, state.Version, VersionRetention.MinAgeMonths, VersionRetention.MaxAgeMonths, VersionRetention.KeepLatest,
            (int)VersionRetention.Grace.TotalDays, state.CountedAt, state.Counts,
            [.. events.Select(e => new VersionCleanupChange(e.OccurredAt, names.GetValueOrDefault(e.ActorId),
                e.Metadata["oldEnabled"] == "true", e.Metadata["newEnabled"] == "true",
                int.Parse(e.Metadata["oldAgeMonths"]!, CultureInfo.InvariantCulture), int.Parse(e.Metadata["newAgeMonths"]!, CultureInfo.InvariantCulture)))]));
    }

    private static IResult Conflict() => Results.Problem(statusCode: StatusCodes.Status409Conflict,
        title: "Someone else changed these settings. Reload to see them first.", extensions: new Dictionary<string, object?> { ["code"] = "version_conflict" });
}
