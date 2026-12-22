using System.Globalization;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Reconciliation;
using MenuX.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace MenuX.Infrastructure.Web;

/// <summary>
/// Admin API limits (section <c>RateLimits</c>; slice 6e, D6-21, product owner 2026-12-21): per user and per business
/// per minute, and new QR codes per business per hour. [S] Values as decided; tune with real traffic.
/// </summary>
public sealed class RateLimitOptions
{
    public const string Section = "RateLimits";

    /// <summary>Off only where a test or tool must not be limited; on everywhere else.</summary>
    public bool Enabled { get; set; } = true;

    public int PerUserPerMinute { get; set; } = 300;

    public int PerBusinessPerMinute { get; set; } = 1_000;

    public int QrCreatePerBusinessPerHour { get; set; } = 100;
}

/// <summary>One counter to increment: its bucket name, window length and limit.</summary>
public sealed record RateLimitBucket(string Name, TimeSpan Window, int Limit);

/// <summary>A counter after the increment: over its limit when <see cref="Hits"/> exceeds the limit.</summary>
public sealed record RateLimitHit(RateLimitBucket Bucket, DateTimeOffset WindowStart, int Hits)
{
    public bool Exceeded => Hits > Bucket.Limit;

    public DateTimeOffset WindowEnd => WindowStart + Bucket.Window;
}

/// <summary>
/// Shared rate-limit counters (D6-21). <see cref="IncrementAsync"/> counts one request in every bucket atomically and
/// returns the new counts; a refused request still counts, so a client that keeps trying stays limited until the
/// window ends.
/// </summary>
public interface IRateLimitStore
{
    Task<IReadOnlyList<RateLimitHit>> IncrementAsync(IReadOnlyList<RateLimitBucket> buckets, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// Fixed-window counters in PostgreSQL (<c>ratelimit.counters</c>): one upsert per request for all its buckets, on its
/// own connection and outside the request's transaction, so the count stays when the request fails. Every API instance
/// increments the same rows, so a limit holds across instances. Buckets are written in name order, so two requests
/// never lock the same rows in opposite order.
/// </summary>
public sealed class PostgresRateLimitStore(NpgsqlDataSource dataSource) : IRateLimitStore
{
    private const string Sql = """
        INSERT INTO ratelimit.counters AS c (bucket, window_start, hits, expires_at)
        SELECT b, s, 1, e FROM unnest(@buckets, @starts, @expires) AS t(b, s, e) ORDER BY b
        ON CONFLICT (bucket, window_start) DO UPDATE SET hits = c.hits + 1
        RETURNING bucket, hits
        """;

    public async Task<IReadOnlyList<RateLimitHit>> IncrementAsync(IReadOnlyList<RateLimitBucket> buckets, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        if (buckets.Count == 0)
        {
            return [];
        }

        var ordered = buckets.OrderBy(b => b.Name, StringComparer.Ordinal).ToList();
        var starts = ordered.Select(b => WindowStart(now, b.Window)).ToList();
        await using var command = dataSource.CreateCommand(Sql);
        command.Parameters.Add(new NpgsqlParameter("buckets", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = ordered.Select(b => b.Name).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("starts", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = starts.Select(s => s.UtcDateTime).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("expires", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)
        {
            Value = ordered.Select((b, i) => (starts[i] + b.Window).UtcDateTime).ToArray(),
        });

        var hits = new Dictionary<string, int>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hits[reader.GetString(0)] = reader.GetInt32(1);
            }
        }

        return [.. ordered.Select((b, i) => new RateLimitHit(b, starts[i], hits[b.Name]))];
    }

    /// <summary>The start of the fixed window containing <paramref name="now"/> (UTC, aligned to the epoch).</summary>
    public static DateTimeOffset WindowStart(DateTimeOffset now, TimeSpan window)
    {
        var ticks = now.UtcTicks - (now.UtcTicks % window.Ticks);
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }
}

/// <summary>
/// The limits of an admin API request (D6-21): after sign-in and tenant resolution, every <c>/api</c> request of a
/// signed-in user counts once for the user and, with a business selected, once for the business. Over a limit:
/// <c>429</c> with <c>Retry-After</c> (seconds until the window ends) and problem code <c>rate_limited</c>. A failing
/// counter store fails the request (no request is served unlimited).
/// </summary>
public sealed class RateLimitMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ITenantContext tenant, IRateLimitStore store, IOptions<RateLimitOptions> options, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tenant);
        var settings = options.Value;
        if (!settings.Enabled || tenant.TenantId is not { } tenantId || !context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // The per-user limit was counted by the tenant resolution (CheckUserAsync), before the business was checked.
        List<RateLimitBucket> buckets = [new($"business:{tenantId:N}", TimeSpan.FromMinutes(1), settings.PerBusinessPerMinute)];
        var refusal = await RateLimits.CheckAsync(store, buckets, clock, context.RequestAborted).ConfigureAwait(false);
        if (refusal is not null)
        {
            await refusal.ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }
}

/// <summary>Named limits for single endpoints, and the shared 429 response.</summary>
public static class RateLimits
{
    /// <summary>New QR codes per business per hour (D6-21).</summary>
    public const string QrCreate = "qr-create";

    /// <summary>
    /// Counts a signed-in user's <c>/api</c> request against the per-user limit. Called by the tenant resolution as soon
    /// as the user is known, before the business header is checked, so requests it refuses (a malformed or foreign
    /// business: 400, 404) use the quota too and can't be sent without limit. Null when the request may go on.
    /// </summary>
    public static async Task<IResult?> CheckUserAsync(HttpContext context, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.RequestServices;
        var settings = services.GetRequiredService<IOptions<RateLimitOptions>>().Value;
        if (!settings.Enabled || !context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return await CheckAsync(services.GetRequiredService<IRateLimitStore>(),
            [new RateLimitBucket($"user:{userId:N}", TimeSpan.FromMinutes(1), settings.PerUserPerMinute)],
            services.GetRequiredService<TimeProvider>(), context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds an endpoint limit counted per business (after the permission check, so only members allowed to make the
    /// change are counted). Each attempt counts, also one that is later refused or replayed.
    /// </summary>
    public static TBuilder RequireRateLimit<TBuilder>(this TBuilder builder, string policy)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var services = context.HttpContext.RequestServices;
            var settings = services.GetRequiredService<IOptions<RateLimitOptions>>().Value;
            if (!settings.Enabled || services.GetRequiredService<ITenantContext>().TenantId is not { } tenantId)
            {
                return await next(context).ConfigureAwait(false);
            }

            var bucket = policy switch
            {
                QrCreate => new RateLimitBucket($"{QrCreate}:{tenantId:N}", TimeSpan.FromHours(1), settings.QrCreatePerBusinessPerHour),
                _ => throw new InvalidOperationException($"Unknown rate-limit policy '{policy}'."),
            };
            return await CheckAsync(services.GetRequiredService<IRateLimitStore>(), [bucket], services.GetRequiredService<TimeProvider>(),
                    context.HttpContext.RequestAborted).ConfigureAwait(false)
                ?? await next(context).ConfigureAwait(false);
        });

    internal static async Task<IResult?> CheckAsync(IRateLimitStore store, IReadOnlyList<RateLimitBucket> buckets, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var hits = await store.IncrementAsync(buckets, now, ct).ConfigureAwait(false);
        var exceeded = hits.Where(h => h.Exceeded).ToList();
        if (exceeded.Count == 0)
        {
            return null;
        }

        var retryAfter = (int)Math.Ceiling((exceeded.Max(h => h.WindowEnd) - now).TotalSeconds);
        return new TooManyRequests(Math.Max(1, retryAfter));
    }

    /// <summary>Adds the shared counters, the options and the middleware's services (API host).</summary>
    public static IServiceCollection AddMenuXRateLimits(this IServiceCollection services)
    {
        services.AddOptions<RateLimitOptions>().BindConfiguration(RateLimitOptions.Section);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IRateLimitStore, PostgresRateLimitStore>();
        return services;
    }

    /// <summary>Counts every <c>/api</c> request; place after the tenant resolution.</summary>
    public static IApplicationBuilder UseMenuXRateLimits(this IApplicationBuilder app) => app.UseMiddleware<RateLimitMiddleware>();

    /// <summary>The worker's sweep that deletes expired counters (platform role).</summary>
    public static IServiceCollection AddRateLimitCleanup(this IServiceCollection services) => services.AddReconcilerSweep<RateLimitCleanupSweep>();

    private sealed class TooManyRequests(int retryAfterSeconds) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            return Results.Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "Too many requests. Wait a moment, then try again.",
                extensions: new Dictionary<string, object?> { ["code"] = "rate_limited", ["retryAfterSeconds"] = retryAfterSeconds })
                .ExecuteAsync(httpContext);
        }
    }
}

/// <summary>Deletes counters whose window ended (D6-21), at most 5,000 per statement until none are left.</summary>
public sealed class RateLimitCleanupSweep(PlatformDataSource platform, TimeProvider clock) : IReconcilerSweep
{
    private const int BatchSize = 5_000;

    public string Name => "ratelimit_cleanup";

    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var total = 0;
        while (true)
        {
            await using var command = platform.DataSource.CreateCommand("""
                DELETE FROM ratelimit.counters WHERE ctid IN (
                    SELECT ctid FROM ratelimit.counters WHERE expires_at < @now LIMIT @batch)
                """);
            command.Parameters.AddWithValue("now", clock.GetUtcNow().UtcDateTime);
            command.Parameters.AddWithValue("batch", BatchSize);
            var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            total += deleted;
            if (deleted < BatchSize)
            {
                return total;
            }
        }
    }
}

/// <summary>The rate-limit counter schema's migrations (<c>ratelimit</c>), owned by this building block.</summary>
public static class RateLimitMigrations
{
    public static ModuleMigrations Definition { get; } =
        new("ratelimit", typeof(RateLimitMigrations).Assembly, "MenuX.RateLimit.Migrations.");
}
