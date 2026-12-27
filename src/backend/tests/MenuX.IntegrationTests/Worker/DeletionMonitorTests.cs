using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MenuX.Infrastructure.Deletion;
using MenuX.IntegrationTests.Api;
using MenuX.Tenancy.Deletion;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MenuX.IntegrationTests.Worker;

/// <summary>
/// Tenant Deletion Monitor (slice 8e-4, D8-7). Protected test groups 1 and 3: read-only, only businesses with a deletion, never
/// the raw error or the erased name. That others get 404: SuperAdminTests, for every /api/platform address.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class DeletionMonitorTests(PostgresFixture db, LocalStackFixture localStack) : IDisposable
{
    private const string List = "/api/platform/deletions";

    private readonly ApiFactory _api = new(db);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Admin => db.AdminConnectionString;

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task It_follows_a_deletion_from_the_request_to_the_end()
    {
        const string Secret = "connection to secret-host-9 refused";
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var provider = worker.Services.GetRequiredService<FakeIdentityProvider>();
        using var superAdmin = await SuperAdminAsync();
        using var owner = await _api.SignInAsync("monitor-owner");
        var slug = $"monitored-{Guid.NewGuid():N}"[..24];
        var tenant = await owner.CreateTenantAsync(slug);
        Assert.Equal(HttpStatusCode.NotFound, (await superAdmin.SendAsync(HttpMethod.Get, $"{List}/{tenant}")).StatusCode); // no deletion

        // The 30 days.
        await owner.SendAsync(HttpMethod.Put, "/api/tenant/deletion", tenant, new { businessName = "Test Bistro" });
        var waiting = await GetAsync(superAdmin, tenant);
        Assert.Equal(("waiting", "Test Bistro", false), (Text(waiting, "state"), Text(waiting, "name"), Flag(waiting)));
        Assert.Equal(TimeSpan.FromDays(30), waiting.GetProperty("eraseAfter").GetDateTimeOffset() - waiting.GetProperty("requestedAt").GetDateTimeOffset());
        Assert.Empty(waiting.GetProperty("stages").EnumerateArray());

        // Erasing, with one stage that fails.
        provider.Failure = new HttpRequestException(Secret);
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = now() - interval '31 days' WHERE id = @t", ("t", tenant));
        await worker.RunErasePassAsync(tenant);
        await worker.RunErasePassAsync(tenant);
        var erasing = await GetAsync(superAdmin, tenant);
        Assert.Equal(("erasing", false), (Text(erasing, "state"), Flag(erasing)));
        Assert.Equal("publishing", Text(erasing.GetProperty("stages")[0], "module"));
        Assert.All(erasing.GetProperty("stages").EnumerateArray(), s => Assert.NotEqual(JsonValueKind.Null, s.GetProperty("startedAt").ValueKind));
        var login = Stage(erasing, "identity");
        Assert.Equal(("retrying", "login_service_unavailable", 1), (Text(login, "state"), Text(login, "lastFailureCode"), login.GetProperty("totalFailures").GetInt32()));
        Assert.True(login.GetProperty("nextAttemptAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);

        // The third failure in a row needs a person, here and in the list. The raw error is stored, but never shown.
        for (var i = 0; i < 2; i++)
        {
            await SetStageAsync(tenant, "identity", "next_attempt_at = now()");
            await worker.RunErasePassAsync(tenant);
        }

        var stuck = await GetAsync(superAdmin, tenant);
        Assert.True(Flag(stuck) && Flag(Stage(stuck, "identity")) && !Flag(Stage(stuck, "publishing")));
        var list = await superAdmin.GetJsonAsync<JsonElement>(List);
        Assert.True(Flag(list.GetProperty("items").EnumerateArray().Single(d => d.GetProperty("businessId").GetGuid() == tenant)));
        Assert.Contains("secret-host-9", await Sql.ScalarAsync<string>(Admin, "SELECT last_error FROM tenancy.tenant_deletion_module_status ms JOIN tenancy.tenant_deletion_jobs j ON j.id = ms.job_id WHERE j.tenant_id = @t AND module = 'identity'", ("t", tenant)), StringComparison.Ordinal);
        foreach (var json in new[] { stuck.GetRawText(), list.GetRawText() })
        {
            Assert.DoesNotContain("secret-host", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(slug, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("lease", json, StringComparison.OrdinalIgnoreCase);
        }

        // It recovers; the counts stay, the alarm goes.
        provider.Failure = null;
        await worker.RunErasePassAsync(tenant);
        await SetStageAsync(tenant, "identity", "next_attempt_at = now()");
        await worker.RunErasePassAsync(tenant);
        login = Stage(await GetAsync(superAdmin, tenant), "identity");
        Assert.Equal((0, 3, false), (login.GetProperty("failuresInARow").GetInt32(), login.GetProperty("totalFailures").GetInt32(), Flag(login)));

        // Completed: ID, dates and status only.
        await worker.EraseAsync(tenant);
        var completed = await GetAsync(superAdmin, tenant);
        Assert.Equal("completed", Text(completed, "state"));
        Assert.Equal(JsonValueKind.Null, completed.GetProperty("name").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, completed.GetProperty("completedAt").ValueKind);
        Assert.Empty(completed.GetProperty("stages").EnumerateArray());
    }

    [Fact]
    public async Task Stuck_means_an_expired_lease_or_an_overdue_task_but_not_waiting_for_publishing()
    {
        using var superAdmin = await SuperAdminAsync();
        var (tenant, job) = (await Sql.CreateTenantAsync(Admin), Guid.CreateVersion7());
        await Sql.ExecuteAsync(Admin, """
            UPDATE tenancy.tenants SET deletion_requested_at = now() - interval '31 days' WHERE id = @t;
            UPDATE tenancy.tenants SET status = 'deleting' WHERE id = @t;
            INSERT INTO tenancy.tenant_deletion_jobs (id, tenant_id, requested_at, grace_until, status) VALUES (@j, @t, now() - interval '31 days', now() - interval '1 day', 'purging');
            INSERT INTO tenancy.tenant_deletion_module_status (job_id, module, status, next_attempt_at)
                SELECT @j, m, 'pending', now() - interval '2 hours' FROM unnest(ARRAY['catalog', 'publishing']) m;
            """, ("t", tenant), ("j", job));

        // Publishing is two hours late. Catalog only waits for it, so it isn't the problem.
        var deletion = await GetAsync(superAdmin, tenant);
        Assert.True(Flag(deletion) && Flag(Stage(deletion, "publishing")));
        Assert.Equal(("waiting_for_publishing", false), (Text(Stage(deletion, "catalog"), "state"), Flag(Stage(deletion, "catalog"))));

        // Running with a valid lease is fine; an expired one means the worker stopped.
        await SetStageAsync(tenant, "publishing", "status = 'running', lease_until = now() + interval '5 minutes', started_at = now()");
        Assert.False(Flag(await GetAsync(superAdmin, tenant)));
        await SetStageAsync(tenant, "publishing", "lease_until = now() - interval '1 minute'");
        Assert.True(Flag(await GetAsync(superAdmin, tenant)));

        // The two checks, and "finishing" once every stage is done.
        await SetStageAsync(tenant, "publishing", "status = 'verifying', verify_stage = 1, verify_after = now() + interval '30 minutes', next_attempt_at = now() + interval '30 minutes', lease_until = NULL");
        await SetStageAsync(tenant, "catalog", "status = 'done', verify_stage = 2, updated_at = now()");
        deletion = await GetAsync(superAdmin, tenant);
        Assert.Equal(("checking", 1), (Text(Stage(deletion, "publishing"), "state"), Stage(deletion, "publishing").GetProperty("check").GetInt32()));
        Assert.False(Flag(deletion));
        await SetStageAsync(tenant, "publishing", "status = 'done', verify_stage = 2, updated_at = now()");
        Assert.Equal("finishing", Text(await GetAsync(superAdmin, tenant), "state"));

        await Sql.ExecuteAsync(Admin, "DELETE FROM tenancy.tenant_deletion_module_status WHERE job_id = @j; DELETE FROM tenancy.tenant_deletion_jobs WHERE id = @j", ("j", job));
    }

    [Fact]
    public async Task The_monitor_login_reads_only_safe_columns_of_businesses_with_a_deletion_and_writes_nothing()
    {
        var (normal, doomed) = (await Sql.CreateTenantAsync(Admin), await Sql.CreateTenantAsync(Admin));
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = now() WHERE id = @t", ("t", doomed));
        await using var connection = new NpgsqlConnection(db.MonitorConnectionString);
        await connection.OpenAsync(Ct);
        async Task<long> CountAsync(string sql)
        {
#pragma warning disable CA2100 // Constant SQL with IDs made by this test.
            await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
        }

        // Settings that open rows to the application open nothing here.
        await CountAsync($"SELECT length(set_config('app.tenant_id', '{normal}', false) || set_config('app.member_tenant_ids', '{normal}', false))");
        foreach (var source in new[] { "tenancy.deletion_monitor_businesses WHERE tenant_id", "tenancy.tenants WHERE id" })
        {
            Assert.Equal(0L, await CountAsync($"SELECT count(*) FROM {source} = '{normal}'"));
            Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM {source} = '{doomed}'"));
        }

        foreach (var sql in new[]
        {
            "SELECT count(last_error) FROM tenancy.tenant_deletion_module_status", "SELECT count(lease_owner) FROM tenancy.tenant_deletion_module_status",
            "SELECT count(slug) FROM tenancy.tenants", "SELECT count(suspended_at) FROM tenancy.tenants",
            "SELECT count(*) FROM tenancy.locations", "SELECT count(*) FROM audit.audit_events", "SELECT count(*) FROM identity.users",
            $"UPDATE tenancy.tenants SET deletion_requested_at = NULL WHERE id = '{doomed}'",
            "UPDATE tenancy.tenant_deletion_module_status SET next_attempt_at = now()", "DELETE FROM tenancy.tenant_deletion_jobs",
            $"SELECT tenancy.super_admin_set_suspension('{normal}', true)",
        })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => CountAsync(sql));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }

        Assert.Equal("f", await Sql.ScalarAsync<string>(Admin,
            "SELECT string_agg(DISTINCT left((rolbypassrls OR rolsuper OR rolcreaterole)::text, 1), '') FROM pg_roles WHERE rolname = 'menux_monitor'"));
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = NULL WHERE id = @t", ("t", doomed));
    }

    [Fact]
    public async Task Opening_is_recorded_and_the_automatic_refresh_is_not()
    {
        using var superAdmin = await SuperAdminAsync();
        var tenant = await Sql.CreateTenantAsync(Admin);
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = now() WHERE id = @t", ("t", tenant));
        foreach (var url in new[] { List, $"{List}/{tenant}" })
        {
            await superAdmin.GetJsonAsync<JsonElement>(url);
            await superAdmin.GetJsonAsync<JsonElement>($"{url}?refresh=true");
        }

        Assert.Equal($"list,{tenant}", await Sql.ScalarAsync<string>(Admin,
            "SELECT string_agg(coalesce(target_id, 'list'), ',' ORDER BY occurred_at, id) FROM audit.audit_events WHERE tenant_id IS NULL AND action = 'deletion_monitor.opened' AND actor_id = @u",
            ("u", superAdmin.UserId)));
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = NULL WHERE id = @t", ("t", tenant));
    }

    [Fact]
    public async Task Calling_a_first_look_a_refresh_does_not_hide_it()
    {
        using var superAdmin = await SuperAdminAsync();
        var (tenant, other) = (await Sql.CreateTenantAsync(Admin), await Sql.CreateTenantAsync(Admin));
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = now() WHERE id IN (@t, @o)", ("t", tenant), ("o", other));
        foreach (var url in new[] { List, $"{List}/{tenant}", $"{List}/{other}" }) // opening one page doesn't cover another
        {
            await superAdmin.GetJsonAsync<JsonElement>($"{url}?refresh=true");
            await superAdmin.GetJsonAsync<JsonElement>($"{url}?refresh=true");
        }

        Assert.Equal($"list,{tenant},{other}", await Sql.ScalarAsync<string>(Admin,
            "SELECT string_agg(coalesce(target_id, 'list'), ',' ORDER BY occurred_at, id) FROM audit.audit_events WHERE tenant_id IS NULL AND action = 'deletion_monitor.opened' AND actor_id = @u",
            ("u", superAdmin.UserId)));
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = NULL WHERE id IN (@t, @o)", ("t", tenant), ("o", other));
    }

    [Fact]
    public async Task The_module_that_goes_first_is_the_one_the_monitor_expects()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        Assert.Equal([DeletionMonitor.FirstModule], worker.Services.GetServices<ITenantDataPurge>().Where(p => p.RunsFirst).Select(p => p.ModuleKey));
    }

    [Fact]
    public void Every_error_becomes_a_safe_code()
    {
        Assert.Equal("timeout", PurgeFailureCodes.From(new TaskCanceledException("x")));
        Assert.Equal("timeout", PurgeFailureCodes.From(new HttpRequestException("x", new TimeoutException())));
        Assert.Equal("login_service_unavailable", PurgeFailureCodes.From(new HttpRequestException("x")));
        Assert.Equal("storage_unavailable", PurgeFailureCodes.From(new Amazon.S3.AmazonS3Exception("x")));
        Assert.Equal("storage_unavailable", PurgeFailureCodes.From(new Amazon.Runtime.AmazonClientException("x", new HttpRequestException("y"))));
        Assert.Equal("database_unavailable", PurgeFailureCodes.From(new NpgsqlException("x")));
        Assert.Equal("unexpected", PurgeFailureCodes.From(new InvalidOperationException("x")));
    }

    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();

    private static bool Flag(JsonElement e) => e.GetProperty("needsAttention").GetBoolean();

    private static JsonElement Stage(JsonElement deletion, string module) =>
        deletion.GetProperty("stages").EnumerateArray().Single(s => Text(s, "module") == module);

    private static Task<JsonElement> GetAsync(ApiClient client, Guid tenant) => client.GetJsonAsync<JsonElement>($"{List}/{tenant}?refresh=true");

    private Task SetStageAsync(Guid tenant, string module, string set) =>
        Sql.ExecuteAsync(Admin, $"UPDATE tenancy.tenant_deletion_module_status ms SET {set} FROM tenancy.tenant_deletion_jobs j WHERE j.id = ms.job_id AND j.tenant_id = @t AND ms.module = @m",
            ("t", tenant), ("m", module));

    private async Task<ApiClient> SuperAdminAsync()
    {
        var client = await _api.SignInAsync("monitor-super");
        await Sql.ExecuteAsync(Admin, "INSERT INTO identity.platform_admins (user_id) VALUES (@u)", ("u", client.UserId));
        return client;
    }
}
