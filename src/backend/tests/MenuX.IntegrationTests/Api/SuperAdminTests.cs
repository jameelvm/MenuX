using System.Net;
using System.Text.Json;
using MenuX.Host.Migrator;
using MenuX.Infrastructure.Web;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MenuX.IntegrationTests.Api;

/// <summary>
/// Super Admin access (slice 8e-2, D8-7): the list, the operator command and the server-side check. Protected test group 1:
/// a Super Admin gets no access to a business, and nobody else gets a Super Admin address. The erase is in TenantErasureTests.
/// </summary>
public sealed class SuperAdminTests(PostgresFixture db) : IDisposable
{
    private const string Access = "/api/platform/access";

    private readonly ApiFactory _api = new(db);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Every_super_admin_address_refuses_everybody_else()
    {
        using var owner = await _api.SignInAsync("sa-owner");
        using var staff = await _api.SignInAsync("sa-staff");
        var tenant = await owner.CreateTenantAsync();
        await TestDb.AddMemberAsync(db, tenant, staff.UserId, TestDb.StaffRole);
        using var signedOut = _api.CreateClient();

        var endpoints = _api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => ("/" + e.RoutePattern.RawText?.TrimStart('/')).StartsWith("/api/platform", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(endpoints);
        foreach (var endpoint in endpoints)
        {
            Assert.True(endpoint.Metadata.GetMetadata<SuperAdminEndpoint>() is not null, $"{endpoint.DisplayName}: RequireSuperAdmin() is missing");
            var url = System.Text.RegularExpressions.Regex.Replace(
                "/" + endpoint.RoutePattern.RawText!.TrimStart('/'), "[{][^}]*[}]", Guid.CreateVersion7().ToString());
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(m => new HttpMethod(m)))
            {
                Assert.Equal(HttpStatusCode.NotFound, (await owner.SendAsync(method, url)).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await owner.SendAsync(method, url, tenant)).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await staff.SendAsync(method, url, tenant)).StatusCode);
                using var anonymous = new HttpRequestMessage(method, new Uri(url, UriKind.Relative));
                Assert.Equal(HttpStatusCode.Unauthorized, (await signedOut.SendAsync(anonymous, Ct)).StatusCode);
            }
        }
    }

    [Fact]
    public async Task The_operator_command_adds_and_removes_at_once_and_is_audited_once_each()
    {
        var email = $"sa-{Guid.NewGuid():N}@example.test";
        using var person = await _api.SignInAsync("sa-person", email);
        Assert.False(await IsSuperAdminInProfileAsync(person));

        Assert.Equal((0, $"{email.ToUpperInvariant()} is now a Super Admin."), await RunAsync("add", email.ToUpperInvariant()));
        Assert.Equal((0, $"{email} is already a Super Admin."), await RunAsync("add", email));
        Assert.Equal(HttpStatusCode.NoContent, (await person.SendAsync(HttpMethod.Get, Access)).StatusCode);
        Assert.True(await IsSuperAdminInProfileAsync(person));
        Assert.Contains(email, (await RunAsync("list")).Output, StringComparison.Ordinal);

        Assert.Equal((0, $"{email} is no longer a Super Admin."), await RunAsync("remove", email));
        Assert.Equal((0, $"{email} isn't a Super Admin."), await RunAsync("remove", email));
        Assert.Equal(HttpStatusCode.NotFound, (await person.SendAsync(HttpMethod.Get, Access)).StatusCode);
        Assert.False(await IsSuperAdminInProfileAsync(person));
        Assert.DoesNotContain(email, (await RunAsync("list")).Output, StringComparison.Ordinal);

        Assert.Equal("super_admin.added,super_admin.removed", await Worker.Sql.ScalarAsync<string>(db.AdminConnectionString,
            "SELECT string_agg(action, ',' ORDER BY occurred_at) FROM audit.audit_events WHERE tenant_id IS NULL AND target_id = @u", ("u", person.UserId.ToString())));
    }

    [Fact]
    public async Task The_command_refuses_unknown_people_and_wrong_use()
    {
        Assert.Equal(1, (await RunAsync("add", $"nobody-{Guid.NewGuid():N}@example.test")).Code);
        Assert.Equal(2, (await RunAsync("add")).Code);
        Assert.Equal(2, (await RunAsync("delete", "x@example.test")).Code);
    }

    [Fact]
    public async Task A_disabled_account_has_no_super_admin_access_and_cannot_be_added()
    {
        var email = $"sa-{Guid.NewGuid():N}@example.test";
        using var person = await _api.SignInAsync("sa-disabled", email);
        await RunAsync("add", email);
        Assert.Equal(HttpStatusCode.NoContent, (await person.SendAsync(HttpMethod.Get, Access)).StatusCode); // the sign-in is cached now

        await Worker.Sql.ExecuteAsync(db.AdminConnectionString, "UPDATE identity.users SET status = 'disabled' WHERE id = @u", ("u", person.UserId));
        Assert.Equal(HttpStatusCode.NotFound, (await person.SendAsync(HttpMethod.Get, Access)).StatusCode);
        Assert.Equal(0, (await RunAsync("remove", email)).Code);
        Assert.Equal(1, (await RunAsync("add", email)).Code);
    }

    [Fact]
    public async Task A_super_admin_gets_no_access_to_a_business()
    {
        var email = $"sa-{Guid.NewGuid():N}@example.test";
        using var superAdmin = await _api.SignInAsync("sa-outsider", email);
        using var owner = await _api.SignInAsync("sa-business");
        var tenant = await owner.CreateTenantAsync();
        await RunAsync("add", email);

        foreach (var url in new[] { "/api/tenant", "/api/members", "/api/menus", "/api/catalog/items", "/api/locations" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await superAdmin.SendAsync(HttpMethod.Get, url, tenant)).StatusCode);
        }

        Assert.Empty(await superAdmin.GetJsonAsync<List<JsonElement>>("/api/me/tenants"));
        await RunAsync("remove", email);
    }

    [Fact]
    public async Task The_application_login_can_neither_read_nor_change_the_list()
    {
        foreach (var sql in new[]
        {
            "SELECT count(*) FROM identity.platform_admins",
            "INSERT INTO identity.platform_admins (user_id) VALUES (gen_random_uuid())",
            "DELETE FROM identity.platform_admins",
            "SELECT * FROM identity.list_platform_admins()",
            "SELECT * FROM identity.set_platform_admin('owner@example.test', true)",
            "SELECT audit.record_operator_event('x', 'user', 'y')",
        })
        {
            await using var connection = new NpgsqlConnection(db.App(applicationName: "super-admin-tests"));
            await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // Constant SQL.
            await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
            var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync(Ct));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }
    }

    private static async Task<bool> IsSuperAdminInProfileAsync(ApiClient client) =>
        (await client.GetJsonAsync<JsonElement>("/api/me")).GetProperty("superAdmin").GetBoolean();

    private async Task<(int Code, string Output)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        var code = await SuperAdminCommand.RunAsync(db.OwnerConnectionString, args, output, Ct);
        return (code, output.ToString().Trim());
    }
}
