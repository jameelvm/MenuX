using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Tenancy.Contracts;
using MenuX.Tenancy.Endpoints;
using Npgsql;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Requesting and cancelling the deletion of a business (slice 8a; D8-1, D8-4). Protected (doc 10 §12.2 item 3):
/// suspension and deletion are independent, and cancelling a deletion never reactivates a suspended business.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class DeletionRequestTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>
{
    private const string Url = "/api/tenant/deletion";
    private const string BusinessName = "Test Bistro";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Admin => db.AdminConnectionString;

    public static TheoryData<bool, bool, string> Transitions()
    {
        var data = new TheoryData<bool, bool, string>();
        foreach (var suspended in new[] { false, true })
        {
            foreach (var requested in new[] { false, true })
            {
                foreach (var change in new[] { "suspend", "lift", "request", "cancel" })
                {
                    data.Add(suspended, requested, change);
                }
            }
        }

        return data;
    }

    /// <summary>Every state × every change: together they cover every order of suspend, lift, request and cancel.</summary>
    [Theory]
    [MemberData(nameof(Transitions))]
    public async Task Suspension_and_deletion_change_independently_and_each_status_change_writes_one_event(bool suspended, bool requested, string change)
    {
        var tenant = await Sql.CreateTenantAsync(Admin);
        if (suspended)
        {
            await SetAsync(tenant, "suspended_at = now()");
        }

        if (requested)
        {
            await SetAsync(tenant, "deletion_requested_at = now()");
        }

        var before = await StateAsync(tenant);
        Assert.Equal(Expected(suspended, requested), before.Status);
        Assert.Equal(before.Version, before.Events);

        await SetAsync(tenant, change switch
        {
            "suspend" => "suspended_at = coalesce(suspended_at, now())",
            "lift" => "suspended_at = NULL",
            "request" => "deletion_requested_at = coalesce(deletion_requested_at, now())",
            _ => "deletion_requested_at = NULL",
        });

        var isSuspended = change == "suspend" || (suspended && change != "lift");
        var isRequested = change == "request" || (requested && change != "cancel");
        var after = await StateAsync(tenant);
        Assert.Equal((Expected(isSuspended, isRequested), isSuspended, isRequested), (after.Status, after.Suspended, after.Requested));
        Assert.Equal(before.Version + (after.Status == before.Status ? 0 : 1), after.Version);
        Assert.Equal(after.Version, after.Events); // the statement never named "status", and the event is still written
    }

    [Fact]
    public async Task Naming_a_status_directly_keeps_the_other_fact()
    {
        var tenant = await Sql.CreateTenantAsync(Admin);
        await SetAsync(tenant, "status = 'suspended'");
        await SetAsync(tenant, "status = 'pending_deletion'");
        Assert.Equal((TenantStatuses.PendingDeletion, true, true), Facts(await StateAsync(tenant)));

        await SetAsync(tenant, "status = 'suspended'"); // already suspended: the deletion request stays
        Assert.Equal((TenantStatuses.PendingDeletion, true, true), Facts(await StateAsync(tenant)));

        await SetAsync(tenant, "status = 'active'"); // cancels the deletion, not the suspension
        Assert.Equal((TenantStatuses.Suspended, true, false), Facts(await StateAsync(tenant)));

        await SetAsync(tenant, "status = 'active'"); // lifts the suspension
        Assert.Equal((TenantStatuses.Active, false, false), Facts(await StateAsync(tenant)));
    }

    [Fact]
    public async Task The_owner_requests_with_the_exact_name_and_cancels()
    {
        using var owner = await host.Api.SignInAsync("owner");
        using var admin = await host.Api.SignInAsync("admin");
        var tenant = await owner.CreateTenantAsync();
        await TestDb.AddMemberAsync(db, tenant, admin.UserId, TestDb.AdminRole);

        // Refusals change nothing.
        Assert.Equal(HttpStatusCode.Forbidden, (await RequestAsync(admin, tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(HttpMethod.Delete, Url, tenant)).StatusCode);
        foreach (var wrong in new[] { null, "", "test bistro", "Test Bistro ", "Test" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await RequestAsync(owner, tenant, wrong)).StatusCode);
        }

        Assert.Equal(new State(TenantStatuses.Active, false, false, 1, 1), await StateAsync(tenant));
        Assert.Empty(await AuditAsync(owner, tenant));

        var requested = await ReadAsync(await RequestAsync(owner, tenant));
        Assert.Equal((TenantStatuses.PendingDeletion, false), (requested.Status, requested.Suspended));
        Assert.Equal(TimeSpan.FromDays(30), requested.Deletion!.EraseAfter - requested.Deletion.RequestedAt);

        // Read-only at once, although this server had "active" cached. The team can still look.
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.SendAsync(HttpMethod.Put, "/api/tenant", tenant, new { displayName = "Late" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(HttpMethod.Get, "/api/tenant", tenant)).StatusCode);

        // Asking again doesn't start the 30 days over.
        Assert.Equal(requested.Deletion, (await ReadAsync(await RequestAsync(owner, tenant))).Deletion);

        var cancelled = await ReadAsync(await owner.SendAsync(HttpMethod.Delete, Url, tenant));
        Assert.Equal((TenantStatuses.Active, null), (cancelled.Status, cancelled.Deletion));
        Assert.Equal(TenantStatuses.Active, (await ReadAsync(await owner.SendAsync(HttpMethod.Delete, Url, tenant))).Status); // nothing left to cancel
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Put, "/api/tenant", tenant, new { displayName = "Back" })).StatusCode);

        Assert.Equal(["tenant.deletion_cancelled", "tenant.deletion_requested"], (await AuditAsync(owner, tenant)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_member_limited_to_a_location_cannot_delete_the_business()
    {
        using var owner = await host.Api.SignInAsync("owner");
        using var limited = await host.Api.SignInAsync("limited-owner");
        var tenant = await owner.CreateTenantAsync();
        var location = await owner.CreateLocationAsync(tenant);
        await TestDb.AddMemberAsync(db, tenant, limited.UserId, Guid.Parse("0193a000-0000-7000-8000-000000000001"), scopedLocation: location);

        Assert.Equal(HttpStatusCode.Forbidden, (await RequestAsync(limited, tenant)).StatusCode);
        Assert.Equal(TenantStatuses.Active, (await StateAsync(tenant)).Status);
    }

    [Fact]
    public async Task Menus_go_offline_and_come_back_only_if_the_business_is_not_suspended()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown);
        await Publish.RequestAsync(w, menu.Id);
        await SettleAsync(host.Worker, w.Tenant);
        Assert.Equal("available", await PublicStatusAsync(w));

        // Active: request takes the menu offline, cancel brings it back.
        await ReadAsync(await RequestAsync(w.Owner, w.Tenant));
        await SettleAsync(host.Worker, w.Tenant);
        Assert.Equal("unavailable", await PublicStatusAsync(w));
        await ReadAsync(await w.Owner.SendAsync(HttpMethod.Delete, Url, w.Tenant));
        await SettleAsync(host.Worker, w.Tenant);
        Assert.Equal("available", await PublicStatusAsync(w));

        // Suspended: the owner can still request and cancel; the menu stays offline throughout.
        await SetAsync(w.Tenant, "suspended_at = now()");
        await SettleAsync(host.Worker, w.Tenant);
        Assert.Equal("unavailable", await PublicStatusAsync(w));
        Assert.True((await ReadAsync(await RequestAsync(w.Owner, w.Tenant))) is { Status: TenantStatuses.PendingDeletion, Suspended: true });
        await SettleAsync(host.Worker, w.Tenant);
        Assert.True((await ReadAsync(await w.Owner.SendAsync(HttpMethod.Delete, Url, w.Tenant))) is { Status: TenantStatuses.Suspended, Deletion: null });
        await SettleAsync(host.Worker, w.Tenant);
        Assert.Equal("unavailable", await PublicStatusAsync(w));
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Owner.SendAsync(HttpMethod.Put, "/api/tenant", w.Tenant, new { displayName = "Late" })).StatusCode);

        // Only lifting the suspension brings it back.
        await SetAsync(w.Tenant, "suspended_at = NULL");
        await SettleAsync(host.Worker, w.Tenant);
        Assert.Equal("available", await PublicStatusAsync(w));
    }

    [Fact]
    public async Task Cancelling_is_possible_until_erasing_starts_and_never_after()
    {
        using var owner = await host.Api.SignInAsync("owner");
        var tenant = await owner.CreateTenantAsync();
        await ReadAsync(await RequestAsync(owner, tenant));
        await SetAsync(tenant, "deletion_requested_at = now() - interval '31 days'");
        await ReadAsync(await owner.SendAsync(HttpMethod.Delete, Url, tenant)); // overdue, but not started yet
        await host.Worker.RunSupervisorAsync();
        Assert.Equal(TenantStatuses.Active, (await StateAsync(tenant)).Status);

        // A suspension neither stops nor extends the grace period.
        await ReadAsync(await RequestAsync(owner, tenant));
        await SetAsync(tenant, "suspended_at = now(), deletion_requested_at = now() - interval '31 days'");
        await host.Worker.RunSupervisorAsync();
        Assert.Equal(TenantStatuses.Deleting, (await StateAsync(tenant)).Status);

        foreach (var response in new[] { await owner.SendAsync(HttpMethod.Delete, Url, tenant), await RequestAsync(owner, tenant) })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("deletion_started", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        }

        // Not from any other path either.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => SetAsync(tenant, "status = 'active'"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        Assert.Equal(TenantStatuses.Deleting, (await StateAsync(tenant)).Status);
    }

    // ---------------------------------------------------------------- helpers

    private sealed record State(string Status, bool Suspended, bool Requested, long Version, long Events);

    private static (string Status, bool Suspended, bool Requested) Facts(State s) => (s.Status, s.Suspended, s.Requested);

    private static string Expected(bool suspended, bool requested) =>
        requested ? TenantStatuses.PendingDeletion : suspended ? TenantStatuses.Suspended : TenantStatuses.Active;

    private Task SetAsync(Guid tenant, string set) =>
        Sql.ExecuteAsync(Admin, $"UPDATE tenancy.tenants SET {set} WHERE id = @t", ("t", tenant));

    private async Task<State> StateAsync(Guid tenant)
    {
        await using var connection = new NpgsqlConnection(Admin);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT status, suspended_at IS NOT NULL, deletion_requested_at IS NOT NULL, status_version,
                   (SELECT count(*) FROM tenancy.outbox o WHERE o.tenant_id = t.id AND o.type = 'tenancy.tenant_status_changed')
            FROM tenancy.tenants t WHERE id = @t
            """, connection);
        command.Parameters.AddWithValue("t", tenant);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return new State(reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetInt64(3), reader.GetInt64(4));
    }

    private static Task<HttpResponseMessage> RequestAsync(ApiClient client, Guid tenant, string? name = BusinessName) =>
        client.SendAsync(HttpMethod.Put, Url, tenant, new { businessName = name });

    private static async Task<TenancyEndpoints.TenantResponse> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<TenancyEndpoints.TenantResponse>(Ct))!;
    }

    private static async Task<List<string>> AuditAsync(ApiClient owner, Guid tenant) =>
        [.. (await owner.GetJsonAsync<List<MenuX.Audit.Endpoints.AuditEndpoints.AuditEventResponse>>("/api/audit", tenant))
            .Select(e => e.Action).Where(a => a.StartsWith("tenant.deletion", StringComparison.Ordinal))];

    private static async Task<string> PublicStatusAsync(PublishWorld w) => (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Status;
}
