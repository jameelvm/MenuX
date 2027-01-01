using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using MenuX.Audit.Endpoints;
using MenuX.Identity.Endpoints;
using MenuX.Infrastructure.Messaging;
using MenuX.IntegrationTests.Api;
using MenuX.Notifications.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MenuX.IntegrationTests.Worker;

/// <summary>
/// Slice 8e-1 (doc 13 §1k D8-8), protected group 1 (doc 10 §12.2): staff invitations by email and removing access. Single
/// use, expiry and the right person; nobody gives more than they have; nothing across businesses; the last owner stays,
/// also when owners are removed at the same moment.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class InvitationTests(PostgresFixture db, LocalStackFixture localStack) : IDisposable
{
    private const string Url = "/api/invitations";

    private readonly ApiFactory _api = new(db);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Admin => db.AdminConnectionString;

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task A_new_person_joins_only_after_accepting_with_the_chosen_role_and_locations()
    {
        await using var worker = await WorkerAsync();
        using var owner = await _api.SignInAsync("inv-owner");
        var tenant = await owner.CreateTenantAsync();
        var downtown = await owner.CreateLocationAsync(tenant);
        await owner.CreateLocationAsync(tenant);
        var address = NewAddress();

        var invited = await InviteAsync(owner, tenant, address.ToUpperInvariant(), "staff", downtown);
        Assert.Equal(("waiting", "sending", "staff"), (invited.Status, invited.EmailStatus, invited.RoleKey));
        Assert.InRange(invited.ExpiresAt - DateTimeOffset.UtcNow, TimeSpan.FromDays(6.99), TimeSpan.FromDays(7));
        var token = await DeliverAsync(worker, tenant, address);
        Assert.Equal("sent", Assert.Single(await ListAsync(owner, tenant)).EmailStatus);

        // The code is stored only as a hash and is in no message.
        Assert.Equal(1L, await Sql.ScalarAsync<long>(Admin,
            "SELECT count(*) FROM identity.invitations WHERE id = @i AND token_hash = sha256(convert_to(@token, 'UTF8'))", ("i", invited.Id), ("token", token)));
        Assert.Equal(JsonSerializer.Serialize(new { sendNumber = 1, invitationId = invited.Id }), (await Sql.ScalarAsync<string>(Admin,
            "SELECT payload::text FROM identity.outbox WHERE tenant_id = @t", ("t", tenant))).Replace(" ", string.Empty, StringComparison.Ordinal));

        // First sign-in with that address comes after the invitation.
        using var person = await _api.SignInAsync("inv-new", address);
        Assert.Equal(HttpStatusCode.NotFound, (await person.SendAsync(HttpMethod.Get, "/api/tenant", tenant)).StatusCode);
        var view = await OkAsync(await person.SendAsync(HttpMethod.Post, Url + "/view", body: new { token }));
        Assert.Equal((tenant, "Test Bistro", "staff", "inv-owner", false), (view.TenantId, view.BusinessName, view.RoleKey, view.InvitedBy, view.AlreadyAccepted));
        Assert.Equal(["Downtown"], view.Locations);
        Assert.Single(await MembersAsync(owner, tenant)); // looking isn't accepting

        await OkAsync(await AcceptAsync(person, token));
        Assert.Equal(HttpStatusCode.OK, (await person.SendAsync(HttpMethod.Get, "/api/tenant", tenant)).StatusCode); // at once, despite the cached refusal
        var member = (await MembersAsync(owner, tenant)).Single(m => m.UserId == person.UserId);
        Assert.Equal(["staff"], member.Roles);
        Assert.Equal([downtown], member.LocationIds);
        Assert.Empty(await ListAsync(owner, tenant));
        Assert.Equal(["invitation.accepted", "invitation.created"], (await AuditAsync(owner, tenant)).Where(a => a.StartsWith("invitation.", StringComparison.Ordinal)).Order());
    }

    [Fact]
    public async Task Only_the_invited_verified_address_can_use_a_link()
    {
        await using var worker = await WorkerAsync();
        using var owner = await _api.SignInAsync("inv-owner");
        using var invited = await _api.SignInAsync("inv-right");
        using var other = await _api.SignInAsync("inv-wrong");
        var tenant = await owner.CreateTenantAsync();
        var token = await InviteAndDeliverAsync(worker, owner, tenant, invited, "admin");

        foreach (var action in new[] { "/view", "/accept" })
        {
            await RefusedAsync(await other.SendAsync(HttpMethod.Post, Url + action, body: new { token }), HttpStatusCode.Forbidden, "invitation_other_person");
            foreach (var wrong in new[] { token[..^1] + (token[^1] == 'A' ? 'E' : 'A'), "x", string.Empty, null })
            {
                await RefusedAsync(await invited.SendAsync(HttpMethod.Post, Url + action, body: new { token = wrong }), HttpStatusCode.NotFound, "invitation_not_valid");
            }

            // The business comes from the link, never from the request.
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.SendAsync(HttpMethod.Post, Url + action, tenant, new { token })).StatusCode);
        }

        Assert.Single(await MembersAsync(owner, tenant));
        await OkAsync(await AcceptAsync(invited, token));
    }

    [Fact]
    public async Task Two_clicks_at_once_add_one_member_and_a_used_link_never_works_again_after_removal()
    {
        await using var worker = await WorkerAsync();
        using var owner = await _api.SignInAsync("inv-owner");
        using var person = await _api.SignInAsync("inv-twice");
        var tenant = await owner.CreateTenantAsync();
        var token = await InviteAndDeliverAsync(worker, owner, tenant, person, "editor");

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => AcceptAsync(person, token)));
        var details = await Task.WhenAll(answers.Select(OkAsync));
        Assert.Single(details, d => !d.AlreadyAccepted);
        Assert.Equal(2, (await MembersAsync(owner, tenant)).Count);
        Assert.Single(await AuditAsync(owner, tenant), a => a == "invitation.accepted");

        var membership = await TestDb.MembershipIdAsync(db, tenant, person.UserId);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendAsync(HttpMethod.Delete, $"/api/members/{membership}", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await person.SendAsync(HttpMethod.Get, "/api/tenant", tenant)).StatusCode); // at once
        await RefusedAsync(await AcceptAsync(person, token), HttpStatusCode.NotFound, "invitation_not_valid");
        Assert.Single(await MembersAsync(owner, tenant));

        // A new invitation brings the person back, with the new role only.
        var again = await InviteAndDeliverAsync(worker, owner, tenant, person, "staff");
        await OkAsync(await AcceptAsync(person, again));
        Assert.Equal(["staff"], (await MembersAsync(owner, tenant)).Single(m => m.UserId == person.UserId).Roles);
    }

    [Fact]
    public async Task Expired_cancelled_and_replaced_links_stop_working()
    {
        await using var worker = await WorkerAsync();
        using var owner = await _api.SignInAsync("inv-owner");
        using var person = await _api.SignInAsync("inv-late");
        var tenant = await owner.CreateTenantAsync();
        var first = await InviteAndDeliverAsync(worker, owner, tenant, person, "editor");
        var id = Assert.Single(await ListAsync(owner, tenant)).Id;

        await Sql.ExecuteAsync(Admin, "UPDATE identity.invitations SET expires_at = now() - interval '1 second' WHERE id = @i", ("i", id));
        await RefusedAsync(await AcceptAsync(person, first), HttpStatusCode.Gone, "invitation_expired");
        Assert.Equal("expired", Assert.Single(await ListAsync(owner, tenant)).Status);

        // One email per minute; "Send again" makes a new link, stops the old one and restarts the seven days.
        await RefusedAsync(await owner.SendAsync(HttpMethod.Post, $"{Url}/{id}/resend", tenant), HttpStatusCode.TooManyRequests, "invitation_too_soon");
        await WaitedAMinuteAsync(id);
        var resent = await owner.SendAsync(HttpMethod.Post, $"{Url}/{id}/resend", tenant);
        Assert.Equal(HttpStatusCode.OK, resent.StatusCode);
        Assert.Equal("waiting", Assert.Single(await ListAsync(owner, tenant)).Status);
        await RefusedAsync(await AcceptAsync(person, first), HttpStatusCode.NotFound, "invitation_not_valid"); // before the new email is sent
        var second = await DeliverAsync(worker, tenant, await AddressAsync(person));
        Assert.NotEqual(first, second);
        await RefusedAsync(await AcceptAsync(person, first), HttpStatusCode.NotFound, "invitation_not_valid");
        await OkAsync(await person.SendAsync(HttpMethod.Post, Url + "/view", body: new { token = second }));

        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendAsync(HttpMethod.Delete, $"{Url}/{id}", tenant)).StatusCode);
        await RefusedAsync(await AcceptAsync(person, second), HttpStatusCode.NotFound, "invitation_not_valid");
        Assert.Equal(HttpStatusCode.NotFound, (await owner.SendAsync(HttpMethod.Post, $"{Url}/{id}/resend", tenant)).StatusCode);
        Assert.Single(await MembersAsync(owner, tenant));
    }

    [Fact]
    public async Task Members_waiting_invitations_and_bad_requests_are_refused()
    {
        using var owner = await _api.SignInAsync("inv-owner");
        using var stranger = await _api.SignInAsync("inv-stranger");
        var tenant = await owner.CreateTenantAsync();
        var foreignLocation = await stranger.CreateLocationAsync(await stranger.CreateTenantAsync());
        var address = NewAddress();
        await InviteAsync(owner, tenant, address, "editor");

        await RefusedAsync(await PostAsync(owner, tenant, await AddressAsync(owner), "editor"), HttpStatusCode.Conflict, "already_member");
        await RefusedAsync(await PostAsync(owner, tenant, address.ToUpperInvariant(), "staff"), HttpStatusCode.Conflict, "already_invited");
        var twice = NewAddress();
        var together = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => PostAsync(owner, tenant, twice, "staff")));
        Assert.Single(together, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(4, together.Count(r => r.StatusCode == HttpStatusCode.Conflict));

        // Someone with an account elsewhere gets the same answer as an unknown address.
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(owner, tenant, await AddressAsync(stranger), "staff")).StatusCode);

        foreach (var bad in new[] { "", "nobody", "a@b", "Eve <eve@example.test>", "two@example.test,three@example.test", "a@example.test\r\nBcc: b@example.test" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(owner, tenant, bad, "editor")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(owner, tenant, NewAddress(), "chef")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(owner, tenant, NewAddress(), "staff", foreignLocation)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(owner, tenant, NewAddress(), "owner", await owner.CreateLocationAsync(tenant))).StatusCode);
        Assert.Equal(3, (await ListAsync(owner, tenant)).Count);
    }

    [Fact]
    public async Task A_business_sends_at_most_fifty_invitations_a_day()
    {
        using var owner = await _api.SignInAsync("inv-many");
        var tenant = await owner.CreateTenantAsync();
        var first = await InviteAsync(owner, tenant, NewAddress(), "staff");
        await Sql.ExecuteAsync(Admin, """
            INSERT INTO identity.invitations (tenant_id, id, email, role_id, status, expires_at, invited_by)
            SELECT tenant_id, gen_random_uuid(), 'p' || n || '@example.test', role_id, 'cancelled', expires_at, invited_by
            FROM identity.invitations, generate_series(1, 49) n WHERE id = @i
            """, ("i", first.Id));
        await RefusedAsync(await PostAsync(owner, tenant, NewAddress(), "staff"), HttpStatusCode.TooManyRequests, "invitation_limit"); // cancelled ones count too
        await Sql.ExecuteAsync(Admin, "UPDATE identity.invitations SET created_at = now() - interval '25 hours' WHERE id = @i", ("i", first.Id));
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(owner, tenant, NewAddress(), "staff")).StatusCode);
    }

    [Fact]
    public async Task Nobody_gives_more_than_they_have()
    {
        await using var worker = await WorkerAsync();
        using var owner = await _api.SignInAsync("inv-owner");
        using var admin = await _api.SignInAsync("inv-admin");
        using var editor = await _api.SignInAsync("inv-editor");
        using var local = await _api.SignInAsync("inv-local");
        var tenant = await owner.CreateTenantAsync();
        var downtown = await owner.CreateLocationAsync(tenant);
        var airport = await owner.CreateLocationAsync(tenant);
        await TestDb.AddMemberAsync(db, tenant, admin.UserId, TestDb.AdminRole);
        await TestDb.AddMemberAsync(db, tenant, editor.UserId, TestDb.EditorRole);
        var localMembership = await TestDb.AddMemberAsync(db, tenant, local.UserId, TestDb.AdminRole, downtown);

        // Admins invite staff, but no owners, and can't touch an owner's invitation or an owner.
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(admin, tenant, NewAddress(), "admin")).StatusCode);
        await RefusedAsync(await PostAsync(admin, tenant, NewAddress(), "owner"), HttpStatusCode.Forbidden, "owner_only");
        var ownerInvitation = await InviteAsync(owner, tenant, NewAddress(), "owner");
        await WaitedAMinuteAsync(ownerInvitation.Id);
        await RefusedAsync(await admin.SendAsync(HttpMethod.Post, $"{Url}/{ownerInvitation.Id}/resend", tenant), HttpStatusCode.Forbidden, "owner_only");
        await RefusedAsync(await admin.SendAsync(HttpMethod.Delete, $"{Url}/{ownerInvitation.Id}", tenant), HttpStatusCode.Forbidden, "owner_only");
        var ownerMembership = await TestDb.MembershipIdAsync(db, tenant, owner.UserId);
        await RefusedAsync(await admin.SendAsync(HttpMethod.Delete, $"/api/members/{ownerMembership}", tenant), HttpStatusCode.Forbidden, "owner_only");
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(editor, tenant, NewAddress(), "staff")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.SendAsync(HttpMethod.Get, Url, tenant)).StatusCode);

        // An admin of one location stays within it: no invitation, change or removal beyond.
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(local, tenant, NewAddress(), "staff", downtown)).StatusCode);
        await RefusedAsync(await PostAsync(local, tenant, NewAddress(), "staff"), HttpStatusCode.Forbidden, "outside_your_rights");
        await RefusedAsync(await PostAsync(local, tenant, NewAddress(), "staff", downtown, airport), HttpStatusCode.Forbidden, "outside_your_rights");
        var editorMembership = await TestDb.MembershipIdAsync(db, tenant, editor.UserId);
        await RefusedAsync(await local.SendAsync(HttpMethod.Delete, $"/api/members/{editorMembership}", tenant), HttpStatusCode.Forbidden, "outside_your_rights");
        await RefusedAsync(await local.SendAsync(HttpMethod.Put, $"/api/members/{editorMembership}/roles", tenant, new { roleKeys = new[] { "staff" } }),
            HttpStatusCode.Forbidden, "outside_your_rights");

        // If the inviter loses the right before the answer, the invitation gives nothing.
        using var friend = await _api.SignInAsync("inv-friend");
        var token = await InviteAndDeliverAsync(worker, admin, tenant, friend, "admin");
        var adminMembership = await TestDb.MembershipIdAsync(db, tenant, admin.UserId);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendAsync(HttpMethod.Delete, $"/api/members/{adminMembership}", tenant)).StatusCode);
        await RefusedAsync(await AcceptAsync(friend, token), HttpStatusCode.NotFound, "invitation_not_valid");

        // Another member who may invite sends it again and now stands for it.
        var friendAddress = await AddressAsync(friend);
        var id = (await ListAsync(owner, tenant)).Single(i => i.Email == friendAddress).Id;
        await WaitedAMinuteAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Post, $"{Url}/{id}/resend", tenant)).StatusCode);
        await OkAsync(await AcceptAsync(friend, await DeliverAsync(worker, tenant, await AddressAsync(friend))));
        Assert.Contains(await MembersAsync(owner, tenant), m => m.MembershipId == localMembership);
    }

    [Fact]
    public async Task Another_business_cannot_see_or_change_an_invitation()
    {
        using var owner = await _api.SignInAsync("inv-owner");
        using var other = await _api.SignInAsync("inv-other");
        var tenant = await owner.CreateTenantAsync();
        var otherTenant = await other.CreateTenantAsync();
        var id = (await InviteAsync(owner, tenant, NewAddress(), "editor")).Id;

        Assert.Empty(await ListAsync(other, otherTenant));
        Assert.Equal(HttpStatusCode.NotFound, (await other.SendAsync(HttpMethod.Delete, $"{Url}/{id}", otherTenant)).StatusCode);
        Assert.Single(await ListAsync(owner, tenant));

        // Below the API: row-level security, and the app role can't read a link's hash or the outbox at all.
        await using var connection = new NpgsqlConnection(db.App());
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var select = new NpgsqlCommand($"SELECT set_config('app.tenant_id', '{otherTenant}', true)", connection, transaction))
        {
            await select.ExecuteNonQueryAsync(Ct);
        }

        await using (var count = new NpgsqlCommand($"SELECT count(*) FROM identity.invitations WHERE id = '{id}'", connection, transaction))
        {
            Assert.Equal(0L, await count.ExecuteScalarAsync(Ct));
        }

        await using var hash = new NpgsqlCommand("SELECT token_hash FROM identity.invitations", connection, transaction);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => hash.ExecuteScalarAsync(Ct))).SqlState);
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("pending_deletion")]
    public async Task Nobody_joins_a_business_that_is_suspended_or_waiting_for_deletion(string status)
    {
        await using var worker = await WorkerAsync();
        using var owner = await _api.SignInAsync("inv-owner");
        using var person = await _api.SignInAsync("inv-blocked");
        var tenant = await owner.CreateTenantAsync();
        var token = await InviteAndDeliverAsync(worker, owner, tenant, person, "editor");
        await InviteAsync(owner, tenant, NewAddress(), "editor");
        await Sql.ExecuteAsync(Admin, status == "suspended"
            ? "UPDATE tenancy.tenants SET suspended_at = now() WHERE id = @t"
            : "UPDATE tenancy.tenants SET deletion_requested_at = now() WHERE id = @t", ("t", tenant));
        Assert.Equal(status, await Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenants WHERE id = @t", ("t", tenant)));

        await RefusedAsync(await AcceptAsync(person, token), HttpStatusCode.Conflict, "business_unavailable");
        Assert.Equal(1L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM identity.memberships WHERE tenant_id = @t", ("t", tenant)));

        // The waiting email task is dropped, not sent.
        await worker.RelayUntilSentAsync(tenant);
        await worker.DrainAsync(QueueNames.Notifications);
        Assert.Equal(1L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM identity.invitations WHERE tenant_id = @t AND sent_at IS NULL", ("t", tenant)));
    }

    [Fact]
    public async Task A_mail_server_that_is_down_or_loses_its_answer_only_delays_the_email()
    {
        await using var worker = await WorkerAsync();
        var emails = worker.Services.GetRequiredService<FakeInvitationEmails>();
        using var owner = await _api.SignInAsync("inv-owner");
        using var person = await _api.SignInAsync("inv-mail");
        await worker.ClearLeftoversAsync(QueueNames.Notifications);
        var tenant = await owner.CreateTenantAsync();
        var address = await AddressAsync(person);
        var id = (await InviteAsync(owner, tenant, address, "editor")).Id;

        emails.Down = true;
        await worker.RelayUntilSentAsync(tenant);
        Assert.Equal(1, await worker.PollAsync(QueueNames.Notifications));
        Assert.Empty(emails.To(address));
        Assert.Equal("sending", Assert.Single(await ListAsync(owner, tenant)).EmailStatus);
        await Sql.ExecuteAsync(Admin, "UPDATE identity.invitations SET requested_at = now() - interval '6 minutes' WHERE id = @i", ("i", id));
        Assert.Equal("failed", Assert.Single(await ListAsync(owner, tenant)).EmailStatus);

        emails.Down = false;
        emails.LoseNextAnswer = true;
        await worker.DrainAsync(QueueNames.Notifications); // sent, answer lost, sent again
        var sent = emails.To(address);
        Assert.Equal(2, sent.Count);
        Assert.Equal("sent", Assert.Single(await ListAsync(owner, tenant)).EmailStatus);
        await RefusedAsync(await AcceptAsync(person, sent[0].Token), HttpStatusCode.NotFound, "invitation_not_valid");
        await OkAsync(await AcceptAsync(person, sent[1].Token));

        // The same task delivered once more does nothing.
        await Sql.ExecuteAsync(Admin, "UPDATE identity.outbox SET published_at = NULL WHERE tenant_id = @t", ("t", tenant));
        await worker.RelayUntilSentAsync(tenant);
        await worker.DrainAsync(QueueNames.Notifications);
        Assert.Equal(2, emails.To(address).Count);
    }

    [Fact]
    public async Task Owners_removed_at_the_same_moment_always_leave_one()
    {
        using var first = await _api.SignInAsync("inv-first");
        using var second = await _api.SignInAsync("inv-second");
        for (var round = 0; round < 5; round++)
        {
            var tenant = await first.CreateTenantAsync();
            var firstMembership = await TestDb.MembershipIdAsync(db, tenant, first.UserId);
            var secondMembership = await TestDb.AddMemberAsync(db, tenant, second.UserId, TestDb.OwnerRole);

            // Removing each other, removing themselves, and stepping down, all at once.
            var results = await Task.WhenAll(
                first.SendAsync(HttpMethod.Delete, $"/api/members/{secondMembership}", tenant),
                second.SendAsync(HttpMethod.Delete, $"/api/members/{firstMembership}", tenant),
                first.SendAsync(HttpMethod.Delete, $"/api/members/{firstMembership}", tenant),
                second.SendAsync(HttpMethod.Put, $"/api/members/{secondMembership}/roles", tenant, new { roleKeys = new[] { "admin" } }));
            Assert.Contains(results, r => r.IsSuccessStatusCode); // two if one steps down first and is then removed
            Assert.Equal(1L, await Sql.ScalarAsync<long>(Admin, """
                SELECT count(*) FROM identity.memberships m JOIN identity.membership_roles r ON r.tenant_id = m.tenant_id AND r.membership_id = m.id
                WHERE m.tenant_id = @t AND m.status = 'active' AND r.role_id = @owner
                """, ("t", tenant), ("owner", TestDb.OwnerRole)));
        }
    }

    [Fact]
    public async Task The_last_owner_cannot_be_removed_and_a_removed_member_loses_every_right()
    {
        using var owner = await _api.SignInAsync("inv-owner");
        using var admin = await _api.SignInAsync("inv-admin");
        var tenant = await owner.CreateTenantAsync();
        var ownerMembership = await TestDb.MembershipIdAsync(db, tenant, owner.UserId);
        var adminMembership = await TestDb.AddMemberAsync(db, tenant, admin.UserId, TestDb.AdminRole);
        await RefusedAsync(await owner.SendAsync(HttpMethod.Delete, $"/api/members/{ownerMembership}", tenant), HttpStatusCode.Conflict, "last_owner");
        Assert.Equal(["owner"], (await MembersAsync(owner, tenant)).Single(m => m.MembershipId == ownerMembership).Roles);

        // A second server still has the admin's old rights cached: changes are refused all the same.
        using var secondServer = new ApiFactory(db);
        using var adminThere = await SignInAgainAsync(secondServer, admin);
        Assert.Equal(HttpStatusCode.OK, (await adminThere.SendAsync(HttpMethod.Get, "/api/members", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendAsync(HttpMethod.Delete, $"/api/members/{adminMembership}", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(adminThere, tenant, NewAddress(), "admin")).StatusCode);
        Assert.Empty(await ListAsync(owner, tenant));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.SendAsync(HttpMethod.Delete, $"/api/members/{adminMembership}", tenant)).StatusCode);
        Assert.Contains("member.removed", await AuditAsync(owner, tenant));
    }

    [Fact]
    public async Task A_members_role_changes_at_once_and_a_new_owner_gets_every_location()
    {
        using var owner = await _api.SignInAsync("role-owner");
        using var admin = await _api.SignInAsync("role-admin");
        using var person = await _api.SignInAsync("role-person");
        using var limitedOwner = await _api.SignInAsync("role-limited-owner");
        var tenant = await owner.CreateTenantAsync();
        var downtown = await owner.CreateLocationAsync(tenant);
        await TestDb.AddMemberAsync(db, tenant, admin.UserId, TestDb.AdminRole);
        var membership = await TestDb.AddMemberAsync(db, tenant, person.UserId, TestDb.EditorRole, downtown);
        Task<HttpResponseMessage> SetAsync(ApiClient by, string role) =>
            by.SendAsync(HttpMethod.Put, $"/api/members/{membership}/roles", tenant, new { roleKeys = new[] { role } });

        // Another role keeps the locations; the person can use it at once, although the old one was cached.
        Assert.Equal(HttpStatusCode.Forbidden, (await person.SendAsync(HttpMethod.Get, "/api/members", tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(admin, "admin")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await person.SendAsync(HttpMethod.Get, "/api/members", tenant)).StatusCode);
        var changed = (await MembersAsync(owner, tenant)).Single(m => m.MembershipId == membership);
        Assert.Equal(["admin"], changed.Roles);
        Assert.Equal([downtown], changed.LocationIds);

        // Only an owner makes an owner, and only one who has the whole business to give.
        await RefusedAsync(await SetAsync(admin, "owner"), HttpStatusCode.Forbidden, "owner_only");
        await TestDb.AddMemberAsync(db, tenant, limitedOwner.UserId, TestDb.OwnerRole, downtown);
        await RefusedAsync(await SetAsync(limitedOwner, "owner"), HttpStatusCode.Forbidden, "outside_your_rights");
        Assert.Equal([downtown], (await MembersAsync(owner, tenant)).Single(m => m.MembershipId == membership).LocationIds);

        Assert.Equal(HttpStatusCode.OK, (await SetAsync(owner, "owner")).StatusCode);
        changed = (await MembersAsync(owner, tenant)).Single(m => m.MembershipId == membership);
        Assert.Equal(["owner"], changed.Roles);
        Assert.Empty(changed.LocationIds);
        await RefusedAsync(await SetAsync(admin, "staff"), HttpStatusCode.Forbidden, "owner_only");
        Assert.Contains("member.roles_changed", await AuditAsync(owner, tenant));
    }

    [Fact]
    public async Task After_signing_in_a_person_sees_and_accepts_only_their_own_waiting_invitations()
    {
        await using var worker = await WorkerAsync();
        using var owner = await _api.SignInAsync("mine-owner");
        using var person = await _api.SignInAsync("mine-person");
        using var other = await _api.SignInAsync("mine-other");
        var tenant = await owner.CreateTenantAsync();
        var suspended = await owner.CreateTenantAsync();
        var downtown = await owner.CreateLocationAsync(tenant);
        var address = await AddressAsync(person);
        Task<List<MyInvitationResponse>> MineAsync(ApiClient client) => client.GetJsonAsync<List<MyInvitationResponse>>("/api/me/invitations");
        Task<HttpResponseMessage> AcceptMineAsync(ApiClient client, Guid id) => client.SendAsync(HttpMethod.Post, $"/api/me/invitations/{id}/accept");

        Assert.Empty(await MineAsync(person));
        var invited = await InviteAsync(owner, tenant, address.ToUpperInvariant(), "staff", downtown);
        var token = await DeliverAsync(worker, tenant, address);
        var expired = await InviteAsync(owner, suspended, address, "editor");

        // The business must be active, and the invitation still valid.
        Assert.Equal(2, (await MineAsync(person)).Count);
        await Sql.ExecuteAsync(Admin, "UPDATE identity.invitations SET expires_at = now() WHERE id = @i", ("i", expired.Id));
        var mine = Assert.Single(await MineAsync(person));
        Assert.Equal((invited.Id, "Test Bistro", "staff", "mine-owner"), (mine.Id, mine.BusinessName, mine.RoleKey, mine.InvitedBy));
        Assert.Equal(["Downtown"], mine.Locations);
        await RefusedAsync(await AcceptMineAsync(person, expired.Id), HttpStatusCode.NotFound, "invitation_not_valid");
        await Sql.ExecuteAsync(Admin, "UPDATE identity.invitations SET expires_at = now() + interval '1 day' WHERE id = @i", ("i", expired.Id));
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET status = 'suspended' WHERE id = @t", ("t", suspended));
        Assert.Single(await MineAsync(person));
        await RefusedAsync(await AcceptMineAsync(person, expired.Id), HttpStatusCode.Conflict, "business_unavailable");

        // Nobody else sees or accepts it (an active account always has a verified email: a database rule).
        Assert.Empty(await MineAsync(other));
        await RefusedAsync(await AcceptMineAsync(other, invited.Id), HttpStatusCode.NotFound, "invitation_not_valid");
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.SendAsync(HttpMethod.Get, "/api/me/invitations", tenant)).StatusCode);
        Assert.Single(await MembersAsync(owner, tenant)); // looking isn't accepting

        // Accepted once, although clicked several times; the emailed link is used up too.
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => AcceptMineAsync(person, invited.Id)));
        Assert.Contains(answers, a => a.StatusCode == HttpStatusCode.OK);
        Assert.All(answers, a => Assert.True(a.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound));
        Assert.Equal(HttpStatusCode.OK, (await person.SendAsync(HttpMethod.Get, "/api/tenant", tenant)).StatusCode);
        Assert.Equal([downtown], (await MembersAsync(owner, tenant)).Single(m => m.UserId == person.UserId).LocationIds);
        Assert.Single(await AuditAsync(owner, tenant), a => a == "invitation.accepted");
        Assert.Empty(await MineAsync(person));
        Assert.True((await OkAsync(await AcceptAsync(person, token))).AlreadyAccepted);
    }

    [Fact]
    public async Task A_member_reads_their_own_role_permissions_and_locations()
    {
        using var owner = await _api.SignInAsync("access-owner");
        using var editor = await _api.SignInAsync("access-editor");
        var tenant = await owner.CreateTenantAsync();
        var downtown = await owner.CreateLocationAsync(tenant);
        var membership = await TestDb.AddMemberAsync(db, tenant, editor.UserId, TestDb.EditorRole, downtown);
        Task<IdentityEndpoints.AccessResponse> AccessAsync(ApiClient client) => client.GetJsonAsync<IdentityEndpoints.AccessResponse>("/api/tenant/access", tenant);

        var all = await AccessAsync(owner);
        Assert.Equal(["owner"], all.Roles);
        Assert.Contains("tenant.delete", all.Permissions);
        Assert.Empty(all.Locations);
        var limited = await AccessAsync(editor);
        Assert.Equal(["editor"], limited.Roles);
        Assert.Equal(["catalog.edit", "item.sold_out", "menu.edit"], limited.Permissions);
        Assert.Equal(new IdentityEndpoints.AccessLocation(downtown, "Downtown"), Assert.Single(limited.Locations));

        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(HttpMethod.Put, $"/api/members/{membership}/roles", tenant, new { roleKeys = new[] { "staff" } })).StatusCode);
        Assert.Equal(["item.sold_out"], (await AccessAsync(editor)).Permissions);
    }

    [Fact]
    public async Task Erasing_a_business_deletes_its_invitations_and_no_others()
    {
        await using var worker = await WorkerAsync();
        using var owner = await _api.SignInAsync("inv-erased");
        using var other = await _api.SignInAsync("inv-stays");
        var doomed = await owner.CreateTenantAsync();
        var kept = await other.CreateTenantAsync();
        await InviteAsync(owner, doomed, NewAddress(), "editor");
        await InviteAsync(other, kept, NewAddress(), "editor");
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = now() - interval '40 days' WHERE id = @t", ("t", doomed));
        await worker.EraseAsync(doomed);
        foreach (var table in new[] { "invitations", "outbox" })
        {
            Assert.Equal(0L, await Sql.ScalarAsync<long>(Admin, $"SELECT count(*) FROM identity.{table} WHERE tenant_id = @t", ("t", doomed)));
            Assert.Equal(1L, await Sql.ScalarAsync<long>(Admin, $"SELECT count(*) FROM identity.{table} WHERE tenant_id = @t", ("t", kept)));
        }
    }

    [Fact]
    public async Task The_real_email_has_both_languages_and_one_link_that_keeps_the_code_out_of_server_logs()
    {
        await using var mailpit = new ContainerBuilder("axllent/mailpit:v1.34.0").WithPortBinding(1025, true).WithPortBinding(8025, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8025).ForPath("/readyz"))).Build();
        await mailpit.StartAsync(Ct);
        await using var worker = await WorkerHarness.CreateAsync(db, localStack,
            services => services.AddSingleton<IInvitationEmails, MenuX.Notifications.Infrastructure.SmtpInvitationEmails>(),
            new Dictionary<string, string?>
            {
                ["Email:Host"] = "127.0.0.1",
                ["Email:Port"] = mailpit.GetMappedPublicPort(1025).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Email:FromAddress"] = "no-reply@menux.example",
                ["Email:AdminUrl"] = "https://localhost:4200",
            });
        var address = NewAddress();
        await worker.Services.GetRequiredService<IInvitationEmails>().SendAsync(
            new InvitationEmail(address, "Joe's <b>Diner</b>\r\nBcc: x@example.test", "editor", "Sara", "the-code"), Ct);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{mailpit.GetMappedPublicPort(8025)}") };
        var message = await http.GetFromJsonAsync<JsonElement>("/api/v1/message/latest", Ct);
        Assert.Equal(address, Assert.Single(message.GetProperty("To").EnumerateArray()).GetProperty("Address").GetString());
        Assert.Empty(message.GetProperty("Bcc").EnumerateArray());
        var text = message.GetProperty("Text").GetString()!;
        var html = message.GetProperty("HTML").GetString()!;
        foreach (var body in new[] { text, html })
        {
            Assert.Contains("https://localhost:4200/invitation#the-code", body, StringComparison.Ordinal);
            Assert.Contains("Your role: Menu editor", body, StringComparison.Ordinal);
            Assert.Contains("محرر القوائم", body, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.Contains("dir=\"rtl\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("smtp.example.com")]
    [InlineData("10.0.0.5")]
    [InlineData("")]
    public async Task Only_a_mail_server_on_this_machine_is_allowed_before_the_aws_phase(string host)
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack,
            services => services.AddSingleton<IInvitationEmails, MenuX.Notifications.Infrastructure.SmtpInvitationEmails>(),
            new Dictionary<string, string?> { ["Email:Host"] = host, ["Email:FromAddress"] = "a@menux.example", ["Email:AdminUrl"] = "https://localhost:4200" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.Services.GetRequiredService<IInvitationEmails>()
            .SendAsync(new InvitationEmail(NewAddress(), "Test", "staff", null, "code"), Ct));
    }

    private Task<WorkerHarness> WorkerAsync() => WorkerHarness.CreateAsync(db, localStack);

    private static string NewAddress() => $"guest-{Guid.NewGuid():N}@example.test";

    private static async Task<string> AddressAsync(ApiClient client) => (await client.GetJsonAsync<IdentityEndpoints.MeResponse>("/api/me")).Email;

    private static Task<HttpResponseMessage> PostAsync(ApiClient client, Guid tenant, string email, string roleKey, params Guid[] locationIds) =>
        client.SendAsync(HttpMethod.Post, Url, tenant, new { email, roleKey, locationIds });

    private static async Task<InvitationResponse> InviteAsync(ApiClient client, Guid tenant, string email, string roleKey, params Guid[] locationIds)
    {
        var response = await PostAsync(client, tenant, email, roleKey, locationIds);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<InvitationResponse>(Ct))!;
    }

    private static Task<List<InvitationResponse>> ListAsync(ApiClient client, Guid tenant) => client.GetJsonAsync<List<InvitationResponse>>(Url, tenant);

    private static Task<List<IdentityEndpoints.MemberResponse>> MembersAsync(ApiClient client, Guid tenant) =>
        client.GetJsonAsync<List<IdentityEndpoints.MemberResponse>>("/api/members", tenant);

    private static async Task<List<string>> AuditAsync(ApiClient client, Guid tenant) =>
        [.. (await client.GetJsonAsync<List<AuditEndpoints.AuditEventResponse>>("/api/audit", tenant)).Select(e => e.Action)];

    private static Task<HttpResponseMessage> AcceptAsync(ApiClient person, string token) =>
        person.SendAsync(HttpMethod.Post, Url + "/accept", body: new { token });

    /// <summary>Runs the email task and returns the code of the newest link sent to the address.</summary>
    private static async Task<string> DeliverAsync(WorkerHarness worker, Guid tenant, string address)
    {
        await worker.RelayUntilSentAsync(tenant);
        await worker.DrainAsync(QueueNames.Notifications);
        return worker.Services.GetRequiredService<FakeInvitationEmails>().To(address)[^1].Token;
    }

    private static async Task<string> InviteAndDeliverAsync(WorkerHarness worker, ApiClient inviter, Guid tenant, ApiClient person, string roleKey)
    {
        var address = await AddressAsync(person);
        await InviteAsync(inviter, tenant, address, roleKey);
        return await DeliverAsync(worker, tenant, address);
    }

    private Task WaitedAMinuteAsync(Guid invitation) =>
        Sql.ExecuteAsync(Admin, "UPDATE identity.invitations SET requested_at = requested_at - interval '61 seconds' WHERE id = @i", ("i", invitation));

    private static async Task<ApiClient> SignInAgainAsync(ApiFactory api, ApiClient client)
    {
        var http = api.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        http.DefaultRequestHeaders.Add("X-Test-Sub", client.Http.DefaultRequestHeaders.GetValues("X-Test-Sub"));
        var again = new ApiClient(http, client.UserId);
        await again.LoadAntiforgeryTokenAsync();
        return again;
    }

    private static async Task<InvitationDetailsResponse> OkAsync(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<InvitationDetailsResponse>(Ct))!;
    }

    private static async Task RefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} {body}");
        Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }
}
