using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Endpoints;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// <c>POST /menus/{id}/publish</c> (doc 04 §4.1; D5-11, D5-18). Protected (doc 10 §12.2 item 8): the
/// documented answer order, idempotency (parallel identical requests, replay, key reuse, expiry without TTL,
/// joined keys), location scope over draft and live locations, cross-tenant isolation and no side effects on
/// any refusal.
/// </summary>
public sealed class PublishRequestTests(PostgresFixture db, PublishRequestTests.Host host) : IClassFixture<PublishRequestTests.Host>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ApiFactory _api = host.Api;

    /// <summary>One API host for the class, with a controllable clock and tenant-status reads that can fail.</summary>
    public sealed class Host : IDisposable
    {
        public Host(PostgresFixture db)
        {
            Api = new ApiFactory(db, services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                var original = services.Single(d => d.ServiceType == typeof(ITenancyApi));
                services.Remove(original);
                services.Add(new ServiceDescriptor(typeof(ITenancyApi), sp => new SwitchableTenancy(
                    (ITenancyApi)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), Faults), original.Lifetime));
            });
        }

        public ApiFactory Api { get; }

        public TestClock Clock { get; } = new();

        public TenancyFaults Faults { get; } = new();

        public void Dispose() => Api.Dispose();
    }

    /// <summary>
    /// Every Publishing write route under a menu; each one must have its scope and idempotency tests here, or in
    /// <see cref="RollbackUnpublishTests"/> (rollback, unpublish).
    /// </summary>
    internal static readonly string[] PublishingWriteRoutes =
        ["POST /api/menus/{menuId:guid}/publish", "POST /api/menus/{menuId:guid}/rollback", "POST /api/menus/{menuId:guid}/unpublish"];

    [Fact]
    public void Every_publishing_write_route_is_covered_by_these_tests() =>
        Assert.Equal(PublishingWriteRoutes.Order(StringComparer.Ordinal), MenuChangeRoutes.WriteRoutes(_api.Services, publishing: true).Order(StringComparer.Ordinal));

    // ---- (1)–(2): permission, then the request itself -----------------------------------------------

    [Fact]
    public async Task Members_without_menu_publish_get_403_before_any_request_check()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var before = await ItemsAsync(w.Tenant);

        Assert.Equal(HttpStatusCode.Forbidden, (await PublishAsync(w.Editor, w, menu.Id, NewKey(), menu.DraftVersion)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PublishAsync(w.Editor, w, menu.Id, key: null, draftVersion: null)).StatusCode);
        Assert.Equal(before, await ItemsAsync(w.Tenant));
    }

    [Fact]
    public async Task A_missing_or_malformed_key_or_version_is_400_with_no_side_effects()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var before = await ItemsAsync(w.Tenant);
        var audit = await AuditAsync(w);

        foreach (var (key, version) in new (string?, long?)[]
        {
            (null, menu.DraftVersion), ("short", menu.DraftVersion), (new string('k', 65), menu.DraftVersion), ("bad key!x", menu.DraftVersion),
            (NewKey(), null), (NewKey(), 0),
        })
        {
            var response = await PublishAsync(w.Owner, w, menu.Id, key, version);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        // 400 comes before 404: an unknown menu with a bad key is still 400.
        Assert.Equal(HttpStatusCode.BadRequest, (await PublishAsync(w.Owner, w, Guid.CreateVersion7(), key: null, menu.DraftVersion)).StatusCode);
        Assert.Equal(before, await ItemsAsync(w.Tenant));
        Assert.Equal(audit, await AuditAsync(w));
    }

    // ---- a new job -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_request_creates_lock_job_key_and_job_message_in_one_transaction()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var key = NewKey();

        var response = await PublishAsync(w.Owner, w, menu.Id, key, menu.DraftVersion);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var job = await JobAsync(response);
        Assert.Equal((JobTypes.Publish, JobStatuses.Requested, menu.DraftVersion, menu.Id), (job.Type, job.Status, job.DraftVersion, job.MenuId));

        var items = await RawItemsAsync(w.Tenant);
        var partition = $"T#{w.Tenant:D}#M#{menu.Id:D}";
        Assert.Equal(job.JobId.ToString("D"), Single(items, partition, "ACTIVEJOB")["jobId"].S);
        Assert.Equal(JobStatuses.Requested, Single(items, partition, $"JOB#{job.JobId:D}")["status"].S);
        var idempotency = Single(items, partition, $"IDEMP#{key}");
        Assert.Equal((job.JobId.ToString("D"), w.Owner.UserId.ToString("D")), (idempotency["jobId"].S, idempotency["userId"].S));
        var outbox = Assert.Single(items, i => i["SK"].S.StartsWith("EVT#", StringComparison.Ordinal) && i["type"].S == PublishingStore.MessagePublishJobRequested);
        Assert.Equal("publishing", outbox["queue"].S);
        Assert.Contains(job.JobId.ToString("D"), outbox["payload"].S, StringComparison.Ordinal);
        Assert.Contains("menu.publish_requested", await AuditAsync(w), StringComparison.Ordinal);

        // Visible through the read endpoints.
        Assert.Equal(job.JobId, (await w.Owner.GetJsonAsync<PublishJobResponse>($"/api/menus/{menu.Id}/publish-jobs/{job.JobId}", w.Tenant)).JobId);
        var publication = await w.Owner.GetJsonAsync<PublicationResponse>($"/api/menus/{menu.Id}/publication", w.Tenant);
        Assert.Equal(("NOT_PUBLISHED", (Guid?)job.JobId), (publication.Status, publication.ActiveJobId));
        Assert.Empty((await w.Owner.GetJsonAsync<PublishedVersionListResponse>($"/api/menus/{menu.Id}/versions", w.Tenant)).Versions);
    }

    // ---- (3) idempotency (D5-11) ---------------------------------------------------------------------

    [Fact]
    public async Task Parallel_identical_requests_create_exactly_one_job()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var key = NewKey();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PublishAsync(w.Owner, w, menu.Id, key, menu.DraftVersion)));
        Assert.All(responses, r => Assert.True(r.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK, $"{(int)r.StatusCode}"));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Accepted);
        var jobs = await Task.WhenAll(responses.Select(JobAsync));
        Assert.Single(jobs.Select(j => j.JobId).Distinct());
        Assert.Single(await JobItemsAsync(w.Tenant, menu.Id));
    }

    [Fact]
    public async Task Parallel_requests_with_different_keys_join_one_job_and_every_key_is_stored()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var keys = Enumerable.Range(0, 6).Select(_ => NewKey()).ToList();

        var responses = await Task.WhenAll(keys.Select(k => PublishAsync(w.Owner, w, menu.Id, k, menu.DraftVersion)));
        var jobs = await Task.WhenAll(responses.Select(JobAsync));
        var jobId = Assert.Single(jobs.Select(j => j.JobId).Distinct());
        Assert.Single(await JobItemsAsync(w.Tenant, menu.Id));
        var items = await RawItemsAsync(w.Tenant);
        Assert.All(keys, k => Assert.Equal(jobId.ToString("D"), Single(items, $"T#{w.Tenant:D}#M#{menu.Id:D}", $"IDEMP#{k}")["jobId"].S));

        // Every key replays to that job.
        foreach (var key in keys)
        {
            var replay = await PublishAsync(w.Owner, w, menu.Id, key, menu.DraftVersion);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(jobId, (await JobAsync(replay)).JobId);
        }
    }

    [Fact]
    public async Task A_joined_key_is_stored_and_replays_the_same_job()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var first = await JobAsync(await PublishAsync(w.Owner, w, menu.Id, NewKey(), menu.DraftVersion));

        // Another member, another key, same draft: joined, 200 with the active job.
        var joinedKey = NewKey();
        var joined = await PublishAsync(w.Admin, w, menu.Id, joinedKey, menu.DraftVersion);
        Assert.Equal(HttpStatusCode.OK, joined.StatusCode);
        Assert.Equal(first.JobId, (await JobAsync(joined)).JobId);
        var stored = Single(await RawItemsAsync(w.Tenant), $"T#{w.Tenant:D}#M#{menu.Id:D}", $"IDEMP#{joinedKey}");
        Assert.Equal((first.JobId.ToString("D"), w.Admin.UserId.ToString("D")), (stored["jobId"].S, stored["userId"].S));

        // Replays: same job; another user or another draft version with that key: 422.
        Assert.Equal(first.JobId, (await JobAsync(await PublishAsync(w.Admin, w, menu.Id, joinedKey, menu.DraftVersion))).JobId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PublishAsync(w.Owner, w, menu.Id, joinedKey, menu.DraftVersion)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PublishAsync(w.Admin, w, menu.Id, joinedKey, menu.DraftVersion + 1)).StatusCode);
    }

    [Fact]
    public async Task Reusing_a_key_for_another_request_or_user_is_422_with_no_side_effects()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var other = await MenuAsync(w, [w.Downtown]);
        var key = NewKey();
        var job = await JobAsync(await PublishAsync(w.Owner, w, menu.Id, key, menu.DraftVersion));
        var before = await ItemsAsync(w.Tenant);

        var reused = await PublishAsync(w.Owner, w, menu.Id, key, menu.DraftVersion + 1);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);
        Assert.Equal("idempotency_key_reused", await CodeAsync(reused));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PublishAsync(w.Admin, w, menu.Id, key, menu.DraftVersion)).StatusCode);
        Assert.Equal(before, await ItemsAsync(w.Tenant));

        // Keys are per menu: the same key on another menu is a new request.
        Assert.Equal(HttpStatusCode.Accepted, (await PublishAsync(w.Owner, w, other.Id, key, other.DraftVersion)).StatusCode);

        // Replay comes before the version check: the original request still answers 200 after an edit.
        await RenameAsync(w, menu);
        var replay = await PublishAsync(w.Owner, w, menu.Id, key, menu.DraftVersion);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(job.JobId, (await JobAsync(replay)).JobId);
    }

    [Fact]
    public async Task An_expired_key_is_replaced_without_depending_on_TTL()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var key = NewKey();
        var job = await JobAsync(await PublishAsync(w.Owner, w, menu.Id, key, menu.DraftVersion));

        // Just before expiry the key still belongs to the owner's request.
        host.Clock.Advance(PublishingStore.IdempotencyWindow - TimeSpan.FromSeconds(1));
        try
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PublishAsync(w.Admin, w, menu.Id, key, menu.DraftVersion)).StatusCode);

            // After expiry the item is still there (DynamoDB Local never runs TTL), but it no longer counts:
            // the admin's request with that key joins the active job and the key is rewritten for the admin.
            host.Clock.Advance(TimeSpan.FromSeconds(2));
            Assert.NotNull(Single(await RawItemsAsync(w.Tenant), $"T#{w.Tenant:D}#M#{menu.Id:D}", $"IDEMP#{key}"));
            var after = await PublishAsync(w.Admin, w, menu.Id, key, menu.DraftVersion);
            Assert.Equal(HttpStatusCode.OK, after.StatusCode);
            Assert.Equal(job.JobId, (await JobAsync(after)).JobId);
            var rewritten = Single(await RawItemsAsync(w.Tenant), $"T#{w.Tenant:D}#M#{menu.Id:D}", $"IDEMP#{key}");
            Assert.Equal(w.Admin.UserId.ToString("D"), rewritten["userId"].S);
        }
        finally
        {
            host.Clock.Reset();
        }
    }

    // ---- (4)–(5): not found, scope, tenant status ------------------------------------------------------

    [Fact]
    public async Task Unknown_and_other_tenants_menus_are_404_with_no_side_effects()
    {
        var w = await WorldAsync();
        var other = await WorldAsync();
        var foreign = await MenuAsync(other, [other.Downtown]);
        var before = await ItemsAsync(other.Tenant);
        var mine = await ItemsAsync(w.Tenant);

        Assert.Equal(HttpStatusCode.NotFound, (await PublishAsync(w.Owner, w, Guid.CreateVersion7(), NewKey(), 1)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PublishAsync(w.Owner, w, foreign.Id, NewKey(), foreign.DraftVersion)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Owner.SendAsync(HttpMethod.Get, $"/api/menus/{foreign.Id}/publication", w.Tenant)).StatusCode);

        // The other tenant's owner sees nothing of it either: their key was never touched.
        Assert.Equal(before, await ItemsAsync(other.Tenant));
        Assert.Equal(mine, await ItemsAsync(w.Tenant));
    }

    [Fact]
    public async Task Limited_members_publish_only_menus_whose_locations_are_all_in_their_scope()
    {
        var w = await WorldAsync();
        var unassigned = await MenuAsync(w, []);
        var both = await MenuAsync(w, [w.Downtown, w.Airport]);
        var airport = await MenuAsync(w, [w.Airport]);
        var downtown = await MenuAsync(w, [w.Downtown]);
        var before = await ItemsAsync(w.Tenant);
        var audit = await AuditAsync(w);

        foreach (var menu in new[] { unassigned, both, airport })
        {
            // 403 even with a stale version (403 before 409).
            Assert.Equal(HttpStatusCode.Forbidden, (await PublishAsync(w.DowntownAdmin, w, menu.Id, NewKey(), menu.DraftVersion)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PublishAsync(w.DowntownAdmin, w, menu.Id, NewKey(), menu.DraftVersion - 1)).StatusCode);
        }

        Assert.Equal(before, await ItemsAsync(w.Tenant));
        Assert.Equal(audit, await AuditAsync(w));
        Assert.Equal(HttpStatusCode.Accepted, (await PublishAsync(w.DowntownAdmin, w, downtown.Id, NewKey(), downtown.DraftVersion)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await PublishAsync(w.Admin, w, unassigned.Id, NewKey(), unassigned.DraftVersion)).StatusCode);
    }

    [Fact]
    public async Task The_tenant_status_is_read_fresh_and_failing_reads_fail_closed()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var before = await ItemsAsync(w.Tenant);

        host.Faults.FailStatusReads = true;
        try
        {
            var unavailable = await PublishAsync(w.Owner, w, menu.Id, NewKey(), menu.DraftVersion);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
            Assert.Equal("tenant_status_unavailable", await CodeAsync(unavailable));
        }
        finally
        {
            host.Faults.FailStatusReads = false;
        }

        // The request pipeline still has "active" cached (60 s); the publish request reads PostgreSQL itself.
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        var suspended = await PublishAsync(w.Owner, w, menu.Id, NewKey(), menu.DraftVersion);
        Assert.Equal(HttpStatusCode.Forbidden, suspended.StatusCode);
        Assert.Equal("tenant_not_active", await CodeAsync(suspended));
        Assert.Equal(before, await ItemsAsync(w.Tenant));
    }

    // ---- (6)–(7): version, active job, archived --------------------------------------------------------

    [Fact]
    public async Task A_stale_draft_version_is_409_with_the_current_version()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var before = await ItemsAsync(w.Tenant);

        var response = await PublishAsync(w.Owner, w, menu.Id, NewKey(), menu.DraftVersion - 1);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("version_conflict", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(menu.DraftVersion, problem.RootElement.GetProperty("currentVersion").GetInt64());
        Assert.Equal(before, await ItemsAsync(w.Tenant));
    }

    [Fact]
    public async Task Another_active_job_is_409_unless_it_publishes_the_same_draft()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var job = await JobAsync(await PublishAsync(w.Owner, w, menu.Id, NewKey(), menu.DraftVersion));
        var edited = await RenameAsync(w, menu);
        var before = await ItemsAsync(w.Tenant);

        var response = await PublishAsync(w.Owner, w, menu.Id, NewKey(), edited);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("publishing_in_progress", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(job.JobId, problem.RootElement.GetProperty("activeJobId").GetGuid());
        Assert.Equal(before, await ItemsAsync(w.Tenant));
    }

    [Fact]
    public async Task Archived_menus_cant_be_published()
    {
        var w = await WorldAsync();
        var menu = await MenuAsync(w, [w.Downtown]);
        var archived = await w.Owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/archive", w.Tenant, new { draftVersion = menu.DraftVersion });
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        var version = (await archived.Content.ReadFromJsonAsync<MenuX.Menus.Endpoints.MenuDraftResponse>(Ct))!.DraftVersion;
        var before = await ItemsAsync(w.Tenant);

        Assert.Equal(HttpStatusCode.BadRequest, (await PublishAsync(w.Owner, w, menu.Id, NewKey(), version)).StatusCode);
        Assert.Equal(before, await ItemsAsync(w.Tenant));
    }

    // ---- helpers --------------------------------------------------------------------------------------

    internal sealed record World(Guid Tenant, Guid Downtown, Guid Airport, Guid Item1, Guid Item2, ApiClient Owner, ApiClient Admin, ApiClient DowntownAdmin, ApiClient Editor);

    private async Task<World> WorldAsync()
    {
        var owner = await _api.SignInAsync("publish-owner");
        var admin = await _api.SignInAsync("publish-admin");
        var downtownAdmin = await _api.SignInAsync("publish-downtown-admin");
        var editor = await _api.SignInAsync("publish-editor");
        var tenant = await owner.CreateTenantAsync();
        var downtown = await owner.CreateLocationAsync(tenant, "downtown");
        var airport = await owner.CreateLocationAsync(tenant, "airport");
        await TestDb.AddMemberAsync(db, tenant, admin.UserId, TestDb.AdminRole);
        await TestDb.AddMemberAsync(db, tenant, downtownAdmin.UserId, TestDb.AdminRole, downtown);
        await TestDb.AddMemberAsync(db, tenant, editor.UserId, TestDb.EditorRole);
        var item1 = await owner.CreateCatalogItemAsync(tenant, name: "Burger");
        var item2 = await owner.CreateCatalogItemAsync(tenant, name: "Fries");
        return new World(tenant, downtown, airport, item1, item2, owner, admin, downtownAdmin, editor);
    }

    private static Task<RouteMenu> MenuAsync(World w, Guid[] locations) => MenuChangeRoutes.BuildAsync(w.Owner, w.Tenant, w.Item1, w.Item2, locations);

    /// <summary>Renames the menu as the owner; returns the new draft version.</summary>
    private static async Task<long> RenameAsync(World w, RouteMenu menu)
    {
        var current = await w.Owner.GetJsonAsync<MenuX.Menus.Endpoints.MenuDraftResponse>($"/api/menus/{menu.Id}", w.Tenant);
        var response = await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}", w.Tenant,
            new { name = new Dictionary<string, string> { ["en-US"] = $"Lunch {Guid.NewGuid():N}" }, draftVersion = current.DraftVersion });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MenuX.Menus.Endpoints.MenuDraftResponse>(Ct))!.DraftVersion;
    }

    internal static Task<HttpResponseMessage> PublishAsync(ApiClient member, World w, Guid menuId, string? key, long? draftVersion) =>
        PublishAsync(member, w.Tenant, menuId, key, draftVersion);

    internal static Task<HttpResponseMessage> PublishAsync(ApiClient member, Guid tenant, Guid menuId, string? key, long? draftVersion) =>
        member.SendAsync(HttpMethod.Post, $"/api/menus/{menuId}/publish", tenant,
            draftVersion is null ? new { } : new { expectedDraftVersion = draftVersion },
            headers: key is null ? null : new Dictionary<string, string> { [PublishingEndpoints.IdempotencyHeader] = key });

    internal static string NewKey() => $"k-{Guid.NewGuid():N}";

    internal static async Task<PublishJobResponse> JobAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted, $"{(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<PublishJobResponse>(body, Json)!;
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return problem.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static async Task<string> AuditAsync(World w) =>
        string.Join('\n', (await w.Owner.GetJsonAsync<List<MenuX.Audit.Endpoints.AuditEndpoints.AuditEventResponse>>("/api/audit?limit=200", w.Tenant))
            .Select(e => $"{e.Id} {e.Action}"));

    private static Dictionary<string, AttributeValue> Single(IEnumerable<Dictionary<string, AttributeValue>> items, string pk, string sk) =>
        Assert.Single(items, i => i["PK"].S == pk && i["SK"].S == sk);

    private static async Task<List<Dictionary<string, AttributeValue>>> JobItemsAsync(Guid tenant, Guid menuId) =>
        [.. (await RawItemsAsync(tenant)).Where(i => i["PK"].S == $"T#{tenant:D}#M#{menuId:D}" && i["SK"].S.StartsWith("JOB#", StringComparison.Ordinal))];

    /// <summary>Every item of the tenant in the Publishing table (strongly consistent scan).</summary>
    /// <summary>
    /// The tenant's Publishing items: their keys from the keys-only TenantIndex (DynamoDB Local updates indexes at
    /// once), then the items themselves with a consistent read. Not a table scan: the shared table grows large.
    /// </summary>
    internal static async Task<List<Dictionary<string, AttributeValue>>> RawItemsAsync(Guid tenant)
    {
        var table = DynamoDbFixture.Table(PublishingTable.Name);
        var keys = new List<Dictionary<string, AttributeValue>>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
            {
                TableName = table,
                IndexName = DynamoKeys.TenantIndex,
                KeyConditionExpression = "#t = :t",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#t"] = DynamoKeys.TenantPk },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = new(DynamoKeys.TenantPartition(tenant)) },
                ExclusiveStartKey = start,
            }, Ct);
            keys.AddRange(page.Items.Select(i => new Dictionary<string, AttributeValue> { [DynamoKeys.Pk] = i[DynamoKeys.Pk], [DynamoKeys.Sk] = i[DynamoKeys.Sk] }));
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);

        var items = new List<Dictionary<string, AttributeValue>>();
        foreach (var chunk in keys.Chunk(100))
        {
            var pending = new Dictionary<string, KeysAndAttributes> { [table] = new() { Keys = [.. chunk], ConsistentRead = true } };
            while (pending.Count > 0)
            {
                var response = await DynamoDbFixture.Current.Client.BatchGetItemAsync(new BatchGetItemRequest { RequestItems = pending }, Ct);
                items.AddRange(response.Responses.GetValueOrDefault(table) ?? []);
                pending = response.UnprocessedKeys is { Count: > 0 } left ? left : [];
            }
        }

        return items;
    }

    /// <summary>The tenant's Publishing items serialized in key order: equal before and after = no side effects.</summary>
    internal static async Task<string> ItemsAsync(Guid tenant)
    {
        var text = new StringBuilder();
        foreach (var item in (await RawItemsAsync(tenant)).OrderBy(i => i[DynamoKeys.TenantSk].S, StringComparer.Ordinal))
        {
            foreach (var (name, value) in item.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                text.Append(name).Append('=').Append(value.S ?? value.N ?? (value.BOOL is { } b ? b.ToString() : null)
                    ?? (value.L is { } l ? $"[{string.Join(',', l.Select(x => x.S ?? x.N))}]" : "?")).Append(';');
            }

            text.Append('\n');
        }

        return text.ToString();
    }
}

/// <summary>A clock the test moves; registered as the host's <see cref="TimeProvider"/>.</summary>
public sealed class TestClock : TimeProvider
{
    private TimeSpan _offset;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;

    public void Advance(TimeSpan by) => _offset += by;

    public void Reset() => _offset = TimeSpan.Zero;
}

public sealed class TenancyFaults
{
    private volatile bool _failStatusReads;

    public bool FailStatusReads
    {
        get => _failStatusReads;
        set => _failStatusReads = value;
    }
}

/// <summary>The real Tenancy API, except that tenant-status reads can be made to fail like a database outage.</summary>
internal sealed class SwitchableTenancy(ITenancyApi inner, TenancyFaults faults) : ITenancyApi
{
    public Task<TenantStatusSnapshot?> GetTenantStatusAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        faults.FailStatusReads ? throw new NpgsqlException("database unavailable") : inner.GetTenantStatusAsync(tenantId, cancellationToken);

    public Task<string?> GetBusinessNameAsync(Guid tenantId, CancellationToken cancellationToken = default) => inner.GetBusinessNameAsync(tenantId, cancellationToken);

    public Task<TenantState?> GetTenantStateAsync(Guid tenantId, CancellationToken cancellationToken = default) => inner.GetTenantStateAsync(tenantId, cancellationToken);

    public Task<TenantFenceResult<T>> RunWhileTenantActiveAsync<T>(
        Guid tenantId, Func<TenantStatusSnapshot, CancellationToken, Task<T>> action, CancellationToken cancellationToken = default) =>
        inner.RunWhileTenantActiveAsync(tenantId, action, cancellationToken);

    public Task<Guid?> RequestTenantStatusRecheckAsync(Guid tenantId, string reason, CancellationToken cancellationToken = default) =>
        inner.RequestTenantStatusRecheckAsync(tenantId, reason, cancellationToken);

    public Task<bool> LocationsBelongToTenantAsync(IReadOnlyCollection<Guid> locationIds, CancellationToken cancellationToken = default) =>
        inner.LocationsBelongToTenantAsync(locationIds, cancellationToken);

    public Task<TenantProfile?> GetCurrentTenantProfileAsync(CancellationToken cancellationToken = default) => inner.GetCurrentTenantProfileAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>> ListTenantLocationIdsAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        inner.ListTenantLocationIdsAsync(tenantId, cancellationToken);

    public Task<LocationRoute?> GetLocationRouteAsync(Guid tenantId, Guid locationId, CancellationToken cancellationToken = default) =>
        inner.GetLocationRouteAsync(tenantId, locationId, cancellationToken);

    public Task<PublicLocationState?> GetPublicLocationStateAsync(Guid tenantId, Guid locationId, CancellationToken cancellationToken = default) =>
        inner.GetPublicLocationStateAsync(tenantId, locationId, cancellationToken);

    public Task<IReadOnlyList<PublicLocationEntry>> ListPublicLocationStatesAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        inner.ListPublicLocationStatesAsync(tenantId, cancellationToken);

    public Task<IReadOnlyList<TenantStatusSnapshot>> ListTenantsForReconcilerAsync(CancellationToken cancellationToken = default) =>
        inner.ListTenantsForReconcilerAsync(cancellationToken);

    public Task<IReadOnlyList<TenantStatusSnapshot>> ListTenantsForTakedownAsync(DateTimeOffset changedSince, CancellationToken cancellationToken = default) =>
        inner.ListTenantsForTakedownAsync(changedSince, cancellationToken);
}
