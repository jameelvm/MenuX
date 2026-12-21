using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Web;
using MenuX.IntegrationTests.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace MenuX.IntegrationTests.Api;

/// <summary>
/// Slice 6e (ADR-11 accepted 2026-12-21; doc 13 §1i D6-21): admin API limits per user per minute, per business per
/// minute and new QR codes per business per hour, kept in shared PostgreSQL counters so every API instance enforces
/// the same limit; <c>429</c> with <c>Retry-After</c>; atomic increments under concurrency; expired counters removed.
/// </summary>
public sealed class RateLimitTests(PostgresFixture db)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A fixed time 15 minutes into an hour: a minute window ends in 60 s, the hour window in 2,700 s.
    private readonly FixedClock _clock = new(new DateTimeOffset(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, 15, 0, TimeSpan.Zero));

    [Fact]
    public async Task A_user_over_the_per_minute_limit_gets_429_with_retry_after_and_others_are_unaffected()
    {
        using var api = Factory(o => o.PerUserPerMinute = 5);
        using var busy = await api.SignInAsync("rl-busy");
        using var other = await api.SignInAsync("rl-other");
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await busy.SendAsync(HttpMethod.Get, "/api/me", null)).StatusCode);
        }

        var refused = await busy.SendAsync(HttpMethod.Get, "/api/me", null);
        await AssertRateLimitedAsync(refused, 60);
        Assert.Equal(HttpStatusCode.OK, (await other.SendAsync(HttpMethod.Get, "/api/me", null)).StatusCode);

        _clock.Advance(TimeSpan.FromMinutes(1)); // a new window
        Assert.Equal(HttpStatusCode.OK, (await busy.SendAsync(HttpMethod.Get, "/api/me", null)).StatusCode);
    }

    [Fact]
    public async Task Requests_refused_for_a_malformed_or_foreign_business_use_the_user_limit_too()
    {
        // Guessing business IDs must not be unlimited: the 400 and 404 answers of the tenant resolution count.
        using var api = Factory(o => o.PerUserPerMinute = 4);
        using var prober = await api.SignInAsync("rl-prober");
        Assert.Equal(HttpStatusCode.NotFound, (await prober.SendAsync(HttpMethod.Get, "/api/tenant", Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await prober.SendAsync(HttpMethod.Get, "/api/tenant", Guid.NewGuid())).StatusCode);
        using (var malformed = new HttpRequestMessage(HttpMethod.Get, "/api/tenant"))
        {
            malformed.Headers.Add("X-Tenant-Id", "not-a-business");
            Assert.Equal(HttpStatusCode.BadRequest, (await prober.Http.SendAsync(malformed, Ct)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await prober.SendAsync(HttpMethod.Get, "/api/tenant", Guid.NewGuid())).StatusCode);
        await AssertRateLimitedAsync(await prober.SendAsync(HttpMethod.Get, "/api/tenant", Guid.NewGuid()), 60);
        await AssertRateLimitedAsync(await prober.SendAsync(HttpMethod.Get, "/api/me", null), 60);
    }

    [Fact]
    public async Task The_business_limit_is_shared_by_its_members_on_every_api_instance()
    {
        // Two API hosts with their own memory, one database: what two instances behind the load balancer are.
        using var first = Factory(o => o.PerBusinessPerMinute = 4);
        using var second = Factory(o => o.PerBusinessPerMinute = 4);
        using var owner = await first.SignInAsync("rl-owner");
        var tenant = await owner.CreateTenantAsync();
        using var member = await second.SignInAsync("rl-member");
        await TestDb.AddMemberAsync(db, tenant, member.UserId, TestDb.AdminRole);
        using var outsider = await second.SignInAsync("rl-outsider");
        var otherTenant = await outsider.CreateTenantAsync();

        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Get, "/api/tenant", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.SendAsync(HttpMethod.Get, "/api/tenant", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Get, "/api/locations", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.SendAsync(HttpMethod.Get, "/api/locations", tenant)).StatusCode);
        await AssertRateLimitedAsync(await member.SendAsync(HttpMethod.Get, "/api/tenant", tenant), 60);
        await AssertRateLimitedAsync(await owner.SendAsync(HttpMethod.Get, "/api/tenant", tenant), 60);

        // Another business, and the members' requests without a business, count separately.
        Assert.Equal(HttpStatusCode.OK, (await outsider.SendAsync(HttpMethod.Get, "/api/tenant", otherTenant)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.SendAsync(HttpMethod.Get, "/api/me", null)).StatusCode);
    }

    [Fact]
    public async Task Concurrent_requests_are_counted_exactly()
    {
        using var api = Factory(o => o.PerUserPerMinute = 10);
        using var user = await api.SignInAsync("rl-burst");
        var responses = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => user.SendAsync(HttpMethod.Get, "/api/me", null)));
        Assert.Equal(10, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(20, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));

        // The store itself: parallel increments of one counter return every count once, none lost.
        var store = api.Services.GetRequiredService<IRateLimitStore>();
        var bucket = new RateLimitBucket($"test:{Guid.NewGuid():N}", TimeSpan.FromMinutes(1), 1_000);
        var hits = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.IncrementAsync([bucket], _clock.GetUtcNow(), Ct), Ct)));
        Assert.Equal(Enumerable.Range(1, 20), hits.Select(h => h.Single().Hits).Order());
    }

    [Fact]
    public async Task New_qr_codes_are_limited_per_business_per_hour()
    {
        using var api = Factory(o => o.QrCreatePerBusinessPerHour = 2);
        using var owner = await api.SignInAsync("rl-qr-owner");
        using var editor = await api.SignInAsync("rl-qr-editor");
        var tenant = await owner.CreateTenantAsync();
        var location = await owner.CreateLocationAsync(tenant);
        await TestDb.AddMemberAsync(db, tenant, editor.UserId, TestDb.EditorRole);

        // A member without qr.manage is refused before the limit and uses none of it.
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsync(editor, tenant, location, "e-1")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(owner, tenant, location, "k-1")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(owner, tenant, location, "k-2")).StatusCode);
        await AssertRateLimitedAsync(await CreateAsync(owner, tenant, location, "k-3"), 2_700);

        // Only creating is limited: the list, images and revoking still work.
        var codes = await owner.GetJsonAsync<MenuX.Publishing.Endpoints.QrCodeListResponse>($"/api/locations/{location}/qr-codes", tenant);
        Assert.Equal(2, codes.Codes.Count);
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Post, $"/api/qr-codes/{codes.Codes[0].Code}/revoke", tenant)).StatusCode);

        _clock.Advance(TimeSpan.FromMinutes(45)); // the next hour
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(owner, tenant, location, "k-4")).StatusCode);
    }

    [Fact]
    public async Task A_failing_counter_store_refuses_the_request()
    {
        using var api = new ApiFactory(db, services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(_clock);
            services.RemoveAll<IRateLimitStore>();
            services.AddSingleton<IRateLimitStore, BrokenStore>();
        });
        using var user = await api.SignInAsync("rl-broken");
        Assert.Equal(HttpStatusCode.InternalServerError, (await user.SendAsync(HttpMethod.Get, "/api/me", null)).StatusCode);
    }

    [Fact]
    public async Task The_cleanup_sweep_removes_expired_counters_only()
    {
        using var api = Factory(_ => { });
        var store = api.Services.GetRequiredService<IRateLimitStore>();
        var old = new RateLimitBucket($"test-old:{Guid.NewGuid():N}", TimeSpan.FromMinutes(1), 10);
        var current = new RateLimitBucket($"test-new:{Guid.NewGuid():N}", TimeSpan.FromHours(1), 10);
        await store.IncrementAsync([old], _clock.GetUtcNow().AddMinutes(-10), Ct);
        await store.IncrementAsync([current], _clock.GetUtcNow(), Ct);

        await using var platform = new PlatformDataSource(NpgsqlDataSource.Create(db.PlatformConnectionString));
        var removed = await new RateLimitCleanupSweep(platform, _clock).RunOnceAsync(Ct);
        Assert.True(removed >= 1);
        Assert.Equal(0L, await CountAsync(old.Name));
        Assert.Equal(1L, await CountAsync(current.Name));

        // The application role may count but not delete; nothing else reads the counters.
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Sql.ExecuteAsync(db.App(), "DELETE FROM ratelimit.counters"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }

    private ApiFactory Factory(Action<RateLimitOptions> limits) => new(db, services =>
    {
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(_clock);
        services.Configure(limits);
    });

    private static Task<HttpResponseMessage> CreateAsync(ApiClient member, Guid tenant, Guid location, string key) =>
        member.SendAsync(HttpMethod.Post, $"/api/locations/{location}/qr-codes", tenant, new { name = "Table" },
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = $"rate-limit-{key}" });

    private static async Task AssertRateLimitedAsync(HttpResponseMessage response, int retryAfterSeconds)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(retryAfterSeconds), response.Headers.RetryAfter?.Delta);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(("rate_limited", retryAfterSeconds), (problem.GetProperty("code").GetString(), problem.GetProperty("retryAfterSeconds").GetInt32()));
    }

    private async Task<long> CountAsync(string bucket) =>
        await Sql.ScalarAsync<long>(db.AdminConnectionString, "SELECT count(*) FROM ratelimit.counters WHERE bucket = @b", ("b", bucket));

    private sealed class FixedClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class BrokenStore : IRateLimitStore
    {
        public Task<IReadOnlyList<RateLimitHit>> IncrementAsync(IReadOnlyList<RateLimitBucket> buckets, DateTimeOffset now, CancellationToken cancellationToken) =>
            throw new NpgsqlException("counter store unavailable");
    }
}
