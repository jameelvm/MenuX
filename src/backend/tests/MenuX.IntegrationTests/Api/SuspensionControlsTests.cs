using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MenuX.Host.Migrator;
using MenuX.IntegrationTests.Worker;
using Npgsql;

namespace MenuX.IntegrationTests.Api;

/// <summary>
/// Suspension controls (slice 8e-3, D8-9). Protected test groups 1 and 8: only a Super Admin suspends, the internal reason
/// never reaches the business, and suspension and deletion stay independent (D8-4). The takedown itself: SuspensionTakedownTests.
/// </summary>
public sealed class SuspensionControlsTests(PostgresFixture db) : IDisposable
{
    private readonly ApiFactory _api = new(db);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Admin => db.AdminConnectionString;

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Suspending_needs_a_reason_and_records_who_when_and_why()
    {
        using var superAdmin = await SuperAdminAsync("Sasha Support");
        using var owner = await _api.SignInAsync("sus-owner");
        var tenant = await owner.CreateTenantAsync();
        var url = Url(tenant);

        foreach (var bad in new object[] { new { }, new { reason = "   " }, new { reason = new string('x', 1001) } })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await superAdmin.SendAsync(HttpMethod.Post, url, body: bad)).StatusCode);
        }

        Assert.Equal(("active", 1L, 0L), await StateAsync(tenant)); // no side effects

        var suspended = await ReadAsync(await superAdmin.SendAsync(HttpMethod.Post, url, body: new { reason = "  Unpaid since May  " }));
        Assert.Equal("suspended", suspended.GetProperty("business").GetProperty("status").GetString());
        var entry = Assert.Single(suspended.GetProperty("history").EnumerateArray());
        Assert.Equal(("suspended", "Sasha Support", "Unpaid since May"),
            (entry.GetProperty("action").GetString(), entry.GetProperty("by").GetString(), entry.GetProperty("reason").GetString()));
        Assert.True((DateTimeOffset.UtcNow - entry.GetProperty("at").GetDateTimeOffset()).Duration() < TimeSpan.FromMinutes(5));
        Assert.Equal(("suspended", 2L, 1L), await StateAsync(tenant));

        // The takedown event was written in the same transaction (D5-7).
        Assert.Equal(1L, await Sql.ScalarAsync<long>(Admin,
            "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t AND payload::text LIKE '%suspended%'", ("t", tenant)));

        await ConflictAsync("already_suspended", await superAdmin.SendAsync(HttpMethod.Post, url, body: new { reason = "again" }));

        var active = await ReadAsync(await superAdmin.SendAsync(HttpMethod.Delete, url));
        Assert.Equal("active", active.GetProperty("business").GetProperty("status").GetString());
        Assert.Equal(["reactivated", "suspended"], active.GetProperty("history").EnumerateArray().Select(e => e.GetProperty("action").GetString()));
        Assert.Equal("Unpaid since May", active.GetProperty("history")[1].GetProperty("reason").GetString()); // kept
        await ConflictAsync("not_suspended", await superAdmin.SendAsync(HttpMethod.Delete, url));
        Assert.Equal(("active", 3L, 2L), await StateAsync(tenant));
    }

    [Fact]
    public async Task The_business_never_sees_the_reason()
    {
        const string Secret = "internal-note-7f3a";
        using var superAdmin = await SuperAdminAsync();
        using var owner = await _api.SignInAsync("sus-hidden");
        using var staff = await _api.SignInAsync("sus-hidden-staff");
        var tenant = await owner.CreateTenantAsync();
        await TestDb.AddMemberAsync(db, tenant, staff.UserId, TestDb.StaffRole);
        await owner.GetJsonAsync<JsonElement>("/api/tenant", tenant); // the active state is cached now
        await ReadAsync(await superAdmin.SendAsync(HttpMethod.Post, Url(tenant), body: new { reason = Secret }));

        // Read-only at once on this server, in spite of the 60 s cache.
        var write = await owner.SendAsync(HttpMethod.Put, "/api/tenant", tenant, new { displayName = "New name" });
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.DoesNotContain(Secret, await write.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var seen = false;
        foreach (var client in new[] { owner, staff })
        {
            foreach (var url in new[]
            {
                "/api/me", "/api/me/tenants", "/api/tenant", "/api/tenant/access", "/api/tenant/exports", "/api/audit?limit=200", "/api/members",
                "/api/locations", "/api/menus", "/api/catalog/settings", $"/api/platform/businesses/{tenant}",
            })
            {
                var body = await (await client.SendAsync(HttpMethod.Get, url, url.StartsWith("/api/me", StringComparison.Ordinal) && url != "/api/members" ? null : tenant))
                    .Content.ReadAsStringAsync(Ct);
                Assert.DoesNotContain(Secret, body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("reason", body, StringComparison.OrdinalIgnoreCase);
                seen |= body.Contains("\"suspended\"", StringComparison.Ordinal);
            }
        }

        Assert.True(seen); // the state itself is visible

        // Nothing the business can read, or that is exported or sent, holds it: exactly one platform event does.
        Assert.Equal(0L, await Sql.ScalarAsync<long>(Admin, """
            SELECT (SELECT count(*) FROM tenancy.tenants t WHERE t.id = @t AND to_jsonb(t)::text LIKE '%' || @s || '%')
                 + (SELECT count(*) FROM tenancy.outbox o WHERE to_jsonb(o)::text LIKE '%' || @s || '%')
                 + (SELECT count(*) FROM audit.audit_events e WHERE e.tenant_id IS NOT NULL AND to_jsonb(e)::text LIKE '%' || @s || '%')
            """, ("t", tenant), ("s", Secret)));
        Assert.Equal(1L, await Sql.ScalarAsync<long>(Admin,
            "SELECT count(*) FROM audit.audit_events WHERE tenant_id IS NULL AND actor_type = 'staff' AND actor_id = @u AND metadata ->> 'reason' = @s",
            ("u", superAdmin.UserId), ("s", Secret)));
    }

    [Fact]
    public async Task The_database_itself_refuses_anyone_who_is_not_a_super_admin()
    {
        using var owner = await _api.SignInAsync("sus-db");
        var tenant = await owner.CreateTenantAsync();
        await using var connection = new NpgsqlConnection(db.App(applicationName: "suspension-tests"));
        await connection.OpenAsync(Ct);
        foreach (var sql in new[]
        {
            $"SELECT * FROM tenancy.super_admin_tenants(NULL, NULL, 10)",
            $"SELECT tenancy.super_admin_set_suspension('{tenant}', true)",
            $"SELECT audit.record_super_admin_event('x', 'tenant', '{tenant}', NULL, '{{}}')",
            $"SELECT * FROM audit.super_admin_events('tenant', '{tenant}', 10)",
        })
        {
            await using var transaction = await connection.BeginTransactionAsync(Ct);
#pragma warning disable CA2100 // Constant SQL with IDs made by this test.
            await using var command = new NpgsqlCommand(
                $"SELECT set_config('app.user_id', '{owner.UserId}', true), set_config('app.tenant_id', '{tenant}', true); {sql}", connection, transaction);
#pragma warning restore CA2100
            var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }

        Assert.Equal(("active", 1L, 0L), await StateAsync(tenant));
    }

    [Fact]
    public async Task Suspension_and_deletion_stay_independent()
    {
        using var superAdmin = await SuperAdminAsync();
        using var owner = await _api.SignInAsync("sus-deletion");
        var tenant = await owner.CreateTenantAsync();

        await ReadAsync(await superAdmin.SendAsync(HttpMethod.Post, Url(tenant), body: new { reason = "fraud check" }));
        var requested = await owner.SendAsync(HttpMethod.Put, "/api/tenant/deletion", tenant, new { businessName = "Test Bistro" });
        Assert.Equal(HttpStatusCode.OK, requested.StatusCode);

        // Lifting the suspension doesn't cancel the deletion.
        var lifted = (await ReadAsync(await superAdmin.SendAsync(HttpMethod.Delete, Url(tenant)))).GetProperty("business");
        Assert.Equal("pending_deletion", lifted.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, lifted.GetProperty("suspendedAt").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, lifted.GetProperty("deletionRequestedAt").ValueKind);

        // Suspended while waiting for deletion: cancelling the deletion doesn't reactivate the business.
        await ReadAsync(await superAdmin.SendAsync(HttpMethod.Post, Url(tenant), body: new { reason = "still open" }));
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Delete, "/api/tenant/deletion", tenant)).StatusCode);
        Assert.Equal("suspended", (await StateAsync(tenant)).Status);
    }

    [Fact]
    public async Task A_business_being_erased_or_unknown_cannot_be_suspended()
    {
        using var superAdmin = await SuperAdminAsync();
        var tenant = await Sql.CreateTenantAsync(Admin);
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET status = 'deleting' WHERE id = @t", ("t", tenant));
        await ConflictAsync("not_possible", await superAdmin.SendAsync(HttpMethod.Post, Url(tenant), body: new { reason = "x" }));
        Assert.Equal(HttpStatusCode.NotFound,
            (await superAdmin.SendAsync(HttpMethod.Post, Url(Guid.CreateVersion7()), body: new { reason = "x" })).StatusCode);
        Assert.Equal(0L, (await StateAsync(tenant)).Events);
    }

    [Fact]
    public async Task Two_super_admins_at_the_same_moment_suspend_once()
    {
        using var first = await SuperAdminAsync();
        using var second = await SuperAdminAsync();
        using var owner = await _api.SignInAsync("sus-race");
        var tenant = await owner.CreateTenantAsync();
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            (i % 2 == 0 ? first : second).SendAsync(HttpMethod.Post, Url(tenant), body: new { reason = $"reason {i}" })));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.OK);
        Assert.Equal(5, answers.Count(a => a.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(("suspended", 2L, 1L), await StateAsync(tenant));
    }

    [Fact]
    public async Task The_list_finds_businesses_by_name_and_address()
    {
        using var superAdmin = await SuperAdminAsync();
        using var owner = await _api.SignInAsync("sus-list");
        var slug = $"find-{Guid.NewGuid():N}"[..20];
        var tenant = await owner.CreateTenantAsync(slug);
        var found = await superAdmin.GetJsonAsync<JsonElement>($"/api/platform/businesses?q={slug.ToUpperInvariant()}");
        var row = Assert.Single(found.GetProperty("items").EnumerateArray());
        Assert.Equal((tenant, slug, "Test Bistro"),
            (row.GetProperty("id").GetGuid(), row.GetProperty("slug").GetString(), row.GetProperty("displayName").GetString()));
        Assert.False(found.GetProperty("hasMore").GetBoolean());

        // Wildcards are ordinary characters.
        Assert.Empty((await superAdmin.GetJsonAsync<JsonElement>("/api/platform/businesses?q=%25_%25")).GetProperty("items").EnumerateArray());
    }

    private static string Url(Guid tenant) => $"/api/platform/businesses/{tenant}/suspension";

    private async Task<ApiClient> SuperAdminAsync(string name = "Super")
    {
        var email = $"super-{Guid.NewGuid():N}@example.test";
        var client = await _api.SignInAsync(name, email);
        using var output = new StringWriter();
        Assert.Equal(0, await SuperAdminCommand.RunAsync(db.OwnerConnectionString, ["add", email], output, Ct));
        return client;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task ConflictAsync(string code, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
    }

    /// <summary>Status, its version, and the number of Super Admin events about the business.</summary>
    private async Task<(string Status, long Version, long Events)> StateAsync(Guid tenant) => (
        await Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenants WHERE id = @t", ("t", tenant)),
        await Sql.ScalarAsync<long>(Admin, "SELECT status_version::bigint FROM tenancy.tenants WHERE id = @t", ("t", tenant)),
        await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM audit.audit_events WHERE tenant_id IS NULL AND actor_type = 'staff' AND target_id = @t",
            ("t", tenant.ToString())));
}
