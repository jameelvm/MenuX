using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MenuX.Identity.Contracts;
using MenuX.Identity.Infrastructure;
using MenuX.Infrastructure.Messaging;
using MenuX.IntegrationTests.Api;
using MenuX.Media.Infrastructure;
using MenuX.Publishing.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MenuX.IntegrationTests.Worker;

/// <summary>
/// Slice 8b, protected group 3 (doc 10 §12.2; doc 07 §7.3): public files first, the checks after 30 minutes and
/// 24 hours, retries with an alarm after 3 failures, login accounts (TI-12), and what stays after a deletion.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class TenantErasureTests(PostgresFixture db, LocalStackFixture localStack, KeycloakFixture keycloak) : IDisposable
{
    internal static readonly Dictionary<string, string?> RealDelays = new()
    {
        ["TenantDeletion:FirstCheckDelay"] = "00:30:00",
        ["TenantDeletion:SecondCheckDelay"] = "1.00:00:00",
    };

    private readonly ApiFactory _api = new(db);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Admin => db.AdminConnectionString;

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Public_files_are_erased_before_anything_else()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await CreateDoomedAsync();
        var bucket = LocalStackFixture.S3Options.BucketName(PublishingTable.PublicDataBucket);
        var key = $"data/t/{tenant}/file.json";
        await localStack.S3.PutObjectAsync(new Amazon.S3.Model.PutObjectRequest { BucketName = bucket, Key = key, ContentBody = "{}" }, Ct);

        await worker.RunErasePassAsync(tenant);
        Assert.Equal("verifying", (await RowAsync(tenant, "publishing")).Status);
        Assert.Empty((await localStack.S3.ListVersionsAsync(new Amazon.S3.Model.ListVersionsRequest { BucketName = bucket, Prefix = key }, Ct)).Versions ?? []);
        foreach (var module in new[] { "audit", "catalog", "identity", "media", "menus", "tenancy" })
        {
            Assert.Equal(("pending", 0), await RowAsync(tenant, module) is var r ? (r.Status, r.Attempts) : default);
        }

        await worker.RunErasePassAsync(tenant);
        Assert.Equal(1, (await RowAsync(tenant, "tenancy")).Attempts);
        await worker.EraseAsync(tenant);
    }

    [Fact]
    public async Task A_late_file_is_found_by_a_check_and_the_checks_start_over()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack, settings: RealDelays);
        var tenant = await CreateDoomedAsync();
        await worker.RunErasePassAsync(tenant);
        await worker.RunErasePassAsync(tenant);
        var media = await RowAsync(tenant, "media");
        Assert.Equal(("verifying", 1), (media.Status, media.Stage));
        Assert.InRange(media.CheckIn, TimeSpan.FromMinutes(28), TimeSpan.FromMinutes(30));

        // Not due: nothing runs.
        await worker.RunErasePassAsync(tenant);
        Assert.Equal(1, (await RowAsync(tenant, "media")).Attempts);

        // First check clean: the second is 24 hours later.
        await MakeDueAsync(tenant, "media");
        await worker.RunErasePassAsync(tenant);
        media = await RowAsync(tenant, "media");
        Assert.Equal(("verifying", 2), (media.Status, media.Stage));
        Assert.InRange(media.CheckIn, TimeSpan.FromHours(23.9), TimeSpan.FromHours(24));

        // A photo job that was still running wrote a file: the second check erases it and starts over at 30 minutes.
        var bucket = LocalStackFixture.S3Options.BucketName(MediaTable.Bucket);
        var prefix = MediaStore.TenantPrefix(tenant);
        await localStack.S3.PutObjectAsync(new Amazon.S3.Model.PutObjectRequest { BucketName = bucket, Key = prefix + "late", ContentBody = "x" }, Ct);
        await MakeDueAsync(tenant, "media");
        await worker.RunErasePassAsync(tenant);
        media = await RowAsync(tenant, "media");
        Assert.Equal(("verifying", 1), (media.Status, media.Stage));
        Assert.InRange(media.CheckIn, TimeSpan.FromMinutes(28), TimeSpan.FromMinutes(30));
        Assert.Empty((await localStack.S3.ListVersionsAsync(new Amazon.S3.Model.ListVersionsRequest { BucketName = bucket, Prefix = prefix }, Ct)).Versions ?? []);

        // Only two clean checks in every module finish the deletion.
        for (var check = 0; check < 2; check++)
        {
            Assert.Equal("deleting", await StatusAsync(tenant));
            await MakeDueAsync(tenant, null);
            await worker.RunErasePassAsync(tenant);
        }

        await worker.RunSupervisorAsync();
        Assert.Equal("deleted", await StatusAsync(tenant));
    }

    [Fact]
    public async Task A_failing_module_is_retried_with_growing_delays_and_raises_the_alarm_after_three_failures()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var provider = worker.Services.GetRequiredService<FakeIdentityProvider>();
        provider.Failure = new TaskCanceledException("Identity provider timed out."); // a timeout counts as a failure
        var tenant = await CreateDoomedAsync();
        var subject = await AddMemberAsync(await CreateUserAsync(), tenant);

        long alarms = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "menux.tenant_deletion.modules_failing")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref alarms, value));
        listener.Start();

        await worker.RunErasePassAsync(tenant);
        foreach (var (failures, minutes) in new[] { (1, 5), (2, 10), (3, 20) })
        {
            Assert.Equal(0, Interlocked.Read(ref alarms));
            await worker.RunErasePassAsync(tenant);
            var row = await RowAsync(tenant, "identity");
            Assert.Equal(("failed", failures), (row.Status, row.Failures));
            Assert.InRange(row.RetryIn, TimeSpan.FromMinutes(minutes - 1), TimeSpan.FromMinutes(minutes));
            await worker.RunErasePassAsync(tenant); // too early: not tried again
            Assert.Equal(failures, (await RowAsync(tenant, "identity")).Attempts);
            await MakeDueAsync(tenant, "identity");
        }

        Assert.Equal(1, Interlocked.Read(ref alarms));
        Assert.Equal("deleting", await StatusAsync(tenant));
        Assert.Equal("done", (await RowAsync(tenant, "catalog")).Status); // the other modules went on

        // The user row is gone, but the account is still on the list, so nothing is forgotten.
        Assert.Equal(1L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM identity.account_deletions WHERE tenant_id = @t", ("t", tenant)));
        provider.Failure = null;
        await worker.EraseAsync(tenant);
        Assert.Contains(subject, provider.Deleted);
        Assert.Equal(0, (await RowAsync(tenant, "identity")).Failures);
        Assert.Equal(0L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM identity.account_deletions WHERE tenant_id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task Login_accounts_are_deleted_only_without_another_business()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var provider = worker.Services.GetRequiredService<FakeIdentityProvider>();
        var (first, second, survivor) = (await CreateDoomedAsync(), await CreateDoomedAsync(), await Sql.CreateTenantAsync(Admin));
        var (inBoth, elsewhere) = (await CreateUserAsync(), await CreateUserAsync());
        var bothSubject = await AddMemberAsync(inBoth, first);
        await AddMemberAsync(inBoth, second);
        var elsewhereSubject = await AddMemberAsync(elsewhere, first);
        await AddMemberAsync(elsewhere, survivor);

        // Both businesses are erased at the same moment: the shared person still goes, exactly once.
        var purge = worker.Services.GetServices<MenuX.Infrastructure.Deletion.ITenantDataPurge>().Single(p => p.ModuleKey == "identity");
        await Task.WhenAll(purge.PurgeAsync(first, Ct), purge.PurgeAsync(second, Ct));
        Assert.Equal([bothSubject], provider.Deleted);
        Assert.DoesNotContain(elsewhereSubject, provider.Deleted);
        Assert.Equal(1L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM identity.users WHERE id = ANY (@ids)", ("ids", new[] { inBoth, elsewhere })));

        await worker.EraseAsync(first);
        await worker.EraseAsync(second);
    }

    [Fact]
    public async Task A_super_admin_keeps_their_account_when_their_business_is_erased()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var provider = worker.Services.GetRequiredService<FakeIdentityProvider>();
        var tenant = await CreateDoomedAsync();
        var (superAdmin, colleague) = (await CreateUserAsync(), await CreateUserAsync());
        var superAdminSubject = await AddMemberAsync(superAdmin, tenant);
        var colleagueSubject = await AddMemberAsync(colleague, tenant);
        await Sql.ExecuteAsync(Admin, "INSERT INTO identity.platform_admins (user_id) VALUES (@u)", ("u", superAdmin));

        await worker.EraseAsync(tenant);

        Assert.Contains(colleagueSubject, provider.Deleted);
        Assert.DoesNotContain(superAdminSubject, provider.Deleted);
        Assert.Equal(superAdmin, await Sql.ScalarAsync<Guid>(Admin, "SELECT id FROM identity.users WHERE id = ANY (@ids)", ("ids", new[] { superAdmin, colleague })));
        Assert.Equal(0L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM identity.memberships WHERE tenant_id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task A_deleted_business_leaves_one_record_without_names_and_its_address_stays_blocked()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var owner = await _api.SignInAsync("erased-owner");
        var slug = $"joes-{Guid.NewGuid():N}"[..20];
        var tenant = await owner.CreateTenantAsync(slug);
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = now() - interval '31 days' WHERE id = @t", ("t", tenant));
        await worker.EraseAsync(tenant);
        await worker.RunSupervisorAsync();

        Assert.Equal($"deleted:{tenant}||", await Sql.ScalarAsync<string>(Admin,
            "SELECT concat_ws('|', slug, legal_name, display_name) FROM tenancy.tenants WHERE id = @t AND created_by IS NULL", ("t", tenant)));
        Assert.Equal(0L, await Sql.ScalarAsync<long>(Admin, "SELECT count(*) FROM audit.audit_events WHERE tenant_id = @t", ("t", tenant)));
        var metadata = await Sql.ScalarAsync<string>(Admin, // fails if there is none, and the count checks for a second one
            "SELECT string_agg(metadata::text, ';') FROM audit.audit_events WHERE tenant_id IS NULL AND action = 'tenant.deleted' AND target_id = @t HAVING count(*) = 1",
            ("t", tenant.ToString()));
        Assert.Contains("itemsDeleted", metadata, StringComparison.Ordinal);
        Assert.DoesNotContain(slug, metadata, StringComparison.Ordinal);

        // Nobody else gets the old address, however it is written.
        using var other = await _api.SignInAsync("other-owner");
        var taken = await other.SendAsync(HttpMethod.Post, "/api/tenants",
            body: new { slug, displayName = "Copy", businessType = "restaurant", countryCode = "US" });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        await other.CreateTenantAsync();
    }

    [Fact]
    public async Task Erasing_a_business_removes_the_suspension_reason_and_keeps_who_and_when()
    {
        const string History = """
            SELECT string_agg(concat_ws(' ', action, actor_id, occurred_at, metadata), ';' ORDER BY occurred_at, id) FROM audit.audit_events
            WHERE tenant_id IS NULL AND actor_type = 'staff' AND target_id = @t
            """;
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var superAdmin = await _api.SignInAsync("erase-reason");
        await Sql.ExecuteAsync(Admin, "INSERT INTO identity.platform_admins (user_id) VALUES (@u)", ("u", superAdmin.UserId));
        var (doomed, other) = (await superAdmin.CreateTenantAsync(), await superAdmin.CreateTenantAsync());
        foreach (var tenant in new[] { doomed, other })
        {
            var url = $"/api/platform/businesses/{tenant}/suspension";
            foreach (var reason in new[] { "Complaint by Jane Roe", "Jane Roe again" })
            {
                Assert.Equal(HttpStatusCode.OK, (await superAdmin.SendAsync(HttpMethod.Post, url, body: new { reason })).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await superAdmin.SendAsync(HttpMethod.Delete, url)).StatusCode);
            }
        }

        var before = await Sql.ScalarAsync<string>(Admin, History, ("t", doomed.ToString()));
        var otherBefore = await Sql.ScalarAsync<string>(Admin, History, ("t", other.ToString()));
        Assert.Contains("Jane Roe", before, StringComparison.Ordinal);

        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = now() - interval '31 days' WHERE id = @t", ("t", doomed));
        await worker.EraseAsync(doomed);

        // Only the text is gone: the four events, the person and the times are unchanged. The other business keeps everything.
        Assert.Equal(
            before.Replace("{\"reason\": \"Complaint by Jane Roe\"}", "{}", StringComparison.Ordinal).Replace("{\"reason\": \"Jane Roe again\"}", "{}", StringComparison.Ordinal),
            await Sql.ScalarAsync<string>(Admin, History, ("t", doomed.ToString())));
        Assert.Equal(otherBefore, await Sql.ScalarAsync<string>(Admin, History, ("t", other.ToString())));
    }

    [Fact]
    public async Task Signing_in_during_the_erase_never_loses_an_account_that_is_in_use()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var provider = worker.Services.GetRequiredService<FakeIdentityProvider>();
        var tenant = await CreateDoomedAsync();
        var people = new[] { await AddMemberAsync(await CreateUserAsync(), tenant), await AddMemberAsync(await CreateUserAsync(), tenant) };

        // While the first account is being deleted, both people sign in.
        var outcomes = new Dictionary<string, ProvisioningOutcome>();
        provider.WhileDeleting = async _ =>
        {
            provider.WhileDeleting = null;
            foreach (var subject in people)
            {
                using var scope = _api.Services.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<IIdentityApi>().EnsureUserAsync(
                    new FirstLoginProfile("https://test.idp", subject, $"{subject}@again.example.test", EmailVerified: true, "Back again"), Ct);
                outcomes[subject] = result.Outcome;
            }
        };
        await worker.EraseAsync(tenant);

        // The account being deleted gets no new user; the other person is back, so their account stays.
        var deleted = Assert.Single(provider.Deleted);
        Assert.Equal(ProvisioningOutcome.Disabled, outcomes[deleted]);
        Assert.Equal(ProvisioningOutcome.Created, outcomes[people.Single(p => p != deleted)]);
    }

    [Fact]
    public async Task Nobody_can_block_a_deletion_by_registering_the_address_it_will_get()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var tenant = await CreateDoomedAsync();
        using var other = await _api.SignInAsync("squatter");
        await other.CreateTenantAsync($"deleted-{tenant}"); // a valid address
        var refused = await other.SendAsync(HttpMethod.Post, "/api/tenants",
            body: new { slug = $"deleted:{tenant}", displayName = "Copy", businessType = "restaurant", countryCode = "US" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        await worker.EraseAsync(tenant);
    }

    [Fact]
    public async Task A_deletion_that_cannot_finish_does_not_hold_up_the_others()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        var (stuck, fine) = (await CreateDoomedAsync(), await CreateDoomedAsync());
        var blocker = await Sql.CreateTenantAsync(Admin);
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET slug = 'deleted:' || @s WHERE id = @t", ("s", stuck.ToString()), ("t", blocker));
        for (var pass = 0; pass < 6; pass++)
        {
            await worker.RunErasePassAsync(stuck);
            await worker.RunErasePassAsync(fine);
        }

        Assert.Equal(("deleting", "deleted"), (await StatusAsync(stuck), await StatusAsync(fine)));
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET slug = @s WHERE id = @t", ("s", $"free-{blocker:N}"), ("t", blocker));
        await worker.EraseAsync(stuck);
    }

    [Fact]
    public async Task The_real_identity_provider_deletes_the_account_and_a_second_delete_is_fine()
    {
        using var http = new HttpClient();
        var settings = new IdentityProviderOptions { Issuer = keycloak.Authority, ClientId = "menux-worker", ClientSecret = "local-worker-secret-change-me" };
        var accounts = new KeycloakAccounts(http, Options.Create(settings));

        using var login = await http.PostAsync(new Uri($"{keycloak.Authority}/protocol/openid-connect/token"), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = settings.ClientId, ["client_secret"] = settings.ClientSecret,
        }), Ct);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("access_token").GetString());
        var users = new Uri(keycloak.Authority.Replace("/realms/", "/admin/realms/", StringComparison.Ordinal) + "/users");
        var created = await http.PostAsJsonAsync(users, new { username = $"{Guid.NewGuid():N}@example.test", email = $"{Guid.NewGuid():N}@example.test", enabled = true }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var account = created.Headers.Location!;

        await accounts.DeleteAsync(keycloak.Authority, account.Segments[^1], Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(account, Ct)).StatusCode);
        await accounts.DeleteAsync(keycloak.Authority, account.Segments[^1], Ct);

        // Anything that can't be confirmed is an error, never a silent skip.
        await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.DeleteAsync("https://other.example.test/realms/menux", "x", Ct));
        settings.ClientSecret = "wrong";
        await Assert.ThrowsAsync<HttpRequestException>(() => accounts.DeleteAsync(keycloak.Authority, "x", Ct));
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Row(string Status, int Stage, int Attempts, int Failures, TimeSpan CheckIn, TimeSpan RetryIn);

    private async Task<Row> RowAsync(Guid tenant, string module)
    {
        var json = await Sql.ScalarAsync<string>(Admin, """
            SELECT json_build_object('s', ms.status, 'v', ms.verify_stage, 'a', ms.attempts, 'f', ms.failures,
                'c', coalesce(extract(epoch FROM ms.verify_after - now()), 0), 'r', coalesce(extract(epoch FROM ms.next_attempt_at - now()), 0))::text
            FROM tenancy.tenant_deletion_module_status ms JOIN tenancy.tenant_deletion_jobs j ON j.id = ms.job_id
            WHERE j.tenant_id = @t AND ms.module = @m
            """, ("t", tenant), ("m", module));
        var e = JsonSerializer.Deserialize<JsonElement>(json);
        return new(e.GetProperty("s").GetString()!, e.GetProperty("v").GetInt32(), e.GetProperty("a").GetInt32(), e.GetProperty("f").GetInt32(),
            TimeSpan.FromSeconds(e.GetProperty("c").GetDouble()), TimeSpan.FromSeconds(e.GetProperty("r").GetDouble()));
    }

    /// <summary>Lets the waiting time of a module (or of all) pass.</summary>
    private Task MakeDueAsync(Guid tenant, string? module) =>
        Sql.ExecuteAsync(Admin, """
            UPDATE tenancy.tenant_deletion_module_status ms SET next_attempt_at = now(), verify_after = CASE WHEN ms.verify_after IS NULL THEN NULL ELSE now() END
            FROM tenancy.tenant_deletion_jobs j WHERE j.id = ms.job_id AND j.tenant_id = @t AND ms.status <> 'done' AND (@m = '' OR ms.module = @m)
            """, ("t", tenant), ("m", module ?? string.Empty));

    private async Task<Guid> CreateDoomedAsync()
    {
        var tenant = await Sql.CreateTenantAsync(Admin);
        await Sql.ExecuteAsync(Admin, "UPDATE tenancy.tenants SET deletion_requested_at = now() - interval '31 days' WHERE id = @t", ("t", tenant));
        return tenant;
    }

    private async Task<Guid> CreateUserAsync()
    {
        var id = Guid.CreateVersion7();
        await Sql.ExecuteAsync(Admin, """
            INSERT INTO identity.users (id, idp_issuer, idp_subject, email, display_name, status, email_verified_at)
            VALUES (@id, 'https://test.idp', @sub, @email, 'Test user', 'active', now())
            """, ("id", id), ("sub", id.ToString()), ("email", $"{id:N}@example.test"));
        return id;
    }

    /// <summary>Returns the user's subject at the identity provider.</summary>
    private async Task<string> AddMemberAsync(Guid user, Guid tenant)
    {
        await Sql.ExecuteAsync(Admin, "INSERT INTO identity.memberships (tenant_id, id, user_id, status) VALUES (@t, @m, @u, 'active')",
            ("t", tenant), ("m", Guid.CreateVersion7()), ("u", user));
        return user.ToString();
    }

    private Task<string> StatusAsync(Guid tenant) =>
        Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenants WHERE id = @t", ("t", tenant));
}
