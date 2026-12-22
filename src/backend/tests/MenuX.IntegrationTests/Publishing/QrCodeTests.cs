using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Amazon.DynamoDBv2.Model;
using Amazon.S3.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing.Application;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Endpoints;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Slice 6e (ADR-11 accepted 2026-12-21; doc 13 §1i D6-20…D6-22). QR codes: 22 random characters, reserved in a permanent
/// hash registry so no code is ever issued twice (also after revocation and the business's deletion); permanent
/// revocation; public QR and route files written by the worker from the authoritative items; location scope and
/// <c>qr.manage</c> (protected group 8); tenant isolation of the global items (group 1, also through the writer); deletion
/// (group 3); rebuild (group 5); late, duplicate and out-of-order projection messages (group 4).
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class QrCodeTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WorkerHarness Worker => host.Worker;

    // ---------------------------------------------------------------- creating

    [Fact]
    public async Task A_new_code_is_random_reserved_listed_and_published_for_guests()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var response = await CreateAsync(w.Owner, w, w.Downtown, "Table 4", "create-key-1");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var code = (await response.Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;

        Assert.Matches("^[A-Za-z0-9_-]{22}$", code.Code);
        Assert.Equal(("Table 4", "ACTIVE", w.Downtown, $"http://localhost:4300/q/{code.Code}"), (code.Name, code.Status, code.LocationId, code.Url));
        Assert.True(await IsReservedAsync(code.Code));
        Assert.Equal(["code_hash", "reserved_at"], await RegistryColumnsAsync()); // the hash only: never the code, never the business

        var list = await w.Owner.GetJsonAsync<QrCodeListResponse>($"/api/locations/{w.Downtown}/qr-codes", w.Tenant);
        Assert.Equal([code.Code], list.Codes.Select(c => c.Code));

        await SettleAsync(Worker, w.Tenant);
        var file = await JsonAsync(PublicRouteStorage.QrKey(code.Code));
        Assert.Equal(
            $$"""{"status":"active","tenantId":"{{w.Tenant}}","locationId":"{{w.Downtown}}","tenantSlug":"{{await TenantSlugAsync(w)}}","locationSlug":"downtown","manifest":"data/t/{{w.Tenant}}/locations/{{w.Downtown}}/manifest.json"}""",
            file!.ToJsonString());
        var route = await JsonAsync(PublicRouteStorage.RouteKey(await TenantSlugAsync(w), "downtown"));
        Assert.Equal(w.Downtown.ToString(), route!["locationId"]!.GetValue<string>());
        Assert.Equal("public, max-age=300", (await MetadataAsync(PublicRouteStorage.QrKey(code.Code))).Headers.CacheControl);

        // The printable images encode exactly the code's address.
        var png = await w.Owner.SendAsync(HttpMethod.Get, $"/api/qr-codes/{code.Code}/image?format=png&size=512", w.Tenant);
        Assert.Equal("image/png", png.Content.Headers.ContentType!.MediaType);
        Assert.Equal(code.Url, Decode(await png.Content.ReadAsByteArrayAsync(Ct)));
        var svg = await w.Owner.SendAsync(HttpMethod.Get, $"/api/qr-codes/{code.Code}/image", w.Tenant);
        Assert.Equal("image/svg+xml", svg.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith("<svg", (await svg.Content.ReadAsStringAsync(Ct)).TrimStart(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Owner.SendAsync(HttpMethod.Get, $"/api/qr-codes/{code.Code}/image?format=gif", w.Tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Owner.SendAsync(HttpMethod.Get, $"/api/qr-codes/{code.Code}/image?size=64", w.Tenant)).StatusCode);
    }

    [Fact]
    public async Task A_retried_create_returns_the_same_code_and_a_reused_key_is_refused()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var first = await (await CreateAsync(w.Owner, w, w.Airport, "Bar", "retry-key-1")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct);
        var again = await CreateAsync(w.Owner, w, w.Airport, "Bar", "retry-key-1");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(first!.Code, (await again.Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!.Code);

        var reused = await CreateAsync(w.Owner, w, w.Airport, "Terrace", "retry-key-1");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);
        Assert.Contains("idempotency_key_reused", await reused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Single((await w.Owner.GetJsonAsync<QrCodeListResponse>($"/api/locations/{w.Airport}/qr-codes", w.Tenant)).Codes);

        foreach (var (name, key) in new[] { ("", "valid-key-1"), (new string('x', 41), "valid-key-2"), ("Table\u00071", "valid-key-3"), ("Table 9", "bad key") })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await CreateAsync(w.Owner, w, w.Airport, name, key)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await w.Owner.SendAsync(HttpMethod.Post, $"/api/locations/{w.Airport}/qr-codes", w.Tenant, new { name = "No key" })).StatusCode);
        Assert.Single((await w.Owner.GetJsonAsync<QrCodeListResponse>($"/api/locations/{w.Airport}/qr-codes", w.Tenant)).Codes);
    }

    // ---------------------------------------------------------------- revoking

    [Fact]
    public async Task Revoking_is_permanent_and_guests_then_see_only_revoked()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var code = (await (await CreateAsync(w.Owner, w, w.Downtown, "Window", "revoke-key-1")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        await SettleAsync(Worker, w.Tenant);

        var revoked = await w.Admin.SendAsync(HttpMethod.Post, $"/api/qr-codes/{code.Code}/revoke", w.Tenant);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        var body = (await revoked.Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        Assert.Equal((QrCodes.Revoked, w.Admin.UserId), (body.Status, body.RevokedBy));
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal("""{"status":"revoked"}""", (await JsonAsync(PublicRouteStorage.QrKey(code.Code)))!.ToJsonString());

        // Again: the same answer, nothing changes; it can't be printed; it stays listed as revoked.
        var again = (await (await w.Owner.SendAsync(HttpMethod.Post, $"/api/qr-codes/{code.Code}/revoke", w.Tenant)).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        Assert.Equal((body.RevokedAt, body.RevokedBy), (again.RevokedAt, again.RevokedBy));
        var image = await w.Owner.SendAsync(HttpMethod.Get, $"/api/qr-codes/{code.Code}/image", w.Tenant);
        Assert.Equal(HttpStatusCode.Conflict, image.StatusCode);
        Assert.Contains("qr_revoked", await image.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal([QrCodes.Revoked], (await w.Owner.GetJsonAsync<QrCodeListResponse>($"/api/locations/{w.Downtown}/qr-codes", w.Tenant)).Codes.Select(c => c.Status));
        Assert.Equal(HttpStatusCode.NotFound, (await w.Owner.SendAsync(HttpMethod.Post, "/api/qr-codes/not-a-code/revoke", w.Tenant)).StatusCode);
    }

    // ---------------------------------------------------------------- who may manage (protected group 8)

    [Fact]
    public async Task Managing_needs_qr_manage_and_the_location_in_scope_while_every_member_can_view()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var editor = await host.Api.SignInAsync("qr-editor");
        await TestDb.AddMemberAsync(db, w.Tenant, editor.UserId, TestDb.EditorRole);
        var airportCode = (await (await CreateAsync(w.Owner, w, w.Airport, "Gate 1", "scope-key-1")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        var reserved = await RegistryCountAsync();

        // No qr.manage: 403 for both changes.
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsync(editor, w, w.Airport, "Gate 2", "scope-key-2")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.SendAsync(HttpMethod.Post, $"/api/qr-codes/{airportCode.Code}/revoke", w.Tenant)).StatusCode);

        // qr.manage, but limited to downtown: 403 at the airport, allowed downtown.
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsync(w.DowntownAdmin, w, w.Airport, "Gate 3", "scope-key-3")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.DowntownAdmin.SendAsync(HttpMethod.Post, $"/api/qr-codes/{airportCode.Code}/revoke", w.Tenant)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(w.DowntownAdmin, w, w.Downtown, "Counter", "scope-key-4")).StatusCode);

        // No side effects of the refusals: one airport code, still active, and only the downtown code reserved since.
        var airport = (await editor.GetJsonAsync<QrCodeListResponse>($"/api/locations/{w.Airport}/qr-codes", w.Tenant)).Codes; // reads aren't scoped
        Assert.Equal([(airportCode.Code, QrCodes.Active)], airport.Select(c => (c.Code, c.Status)));
        Assert.Equal(HttpStatusCode.OK, (await w.DowntownAdmin.SendAsync(HttpMethod.Get, $"/api/qr-codes/{airportCode.Code}/image", w.Tenant)).StatusCode);
        Assert.Equal(reserved + 1, await RegistryCountAsync());
    }

    [Fact]
    public async Task Another_business_cannot_change_a_code_even_through_the_writer()
    {
        host.Reset();
        var a = await WorldAsync(db, host.Api);
        var b = await WorldAsync(db, host.Api);
        var code = (await (await CreateAsync(a.Owner, a, a.Downtown, "Table 1", "writer-key-1")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;

        await using var scope = PlatformTenantScope.Create(Worker.Services.GetRequiredService<IServiceScopeFactory>(), b.Tenant);
        var writer = scope.ServiceProvider.GetRequiredService<DynamoItemWriter>();
        var key = PublishingStore.QrKey(code.Code);
        await Assert.ThrowsAsync<ConditionalCheckFailedException>(() => writer.ExecuteAsync(
            writer.Update(PublishingTable.Name, key, new DynamoUpdate().Set("status", new(QrCodes.Revoked))), Ct));
        await Assert.ThrowsAsync<ConditionalCheckFailedException>(() => writer.ExecuteAsync(writer.Delete(PublishingTable.Name, key), Ct));
        await Assert.ThrowsAsync<ConditionalCheckFailedException>(() => writer.ExecuteAsync(
            writer.Upsert(PublishingTable.Name, key, new Dictionary<string, AttributeValue> { ["status"] = new(QrCodes.Revoked) }, IntentionalUpsert.IdempotencyKey), Ct));
        Assert.Null(await scope.ServiceProvider.GetRequiredService<PublishingStore>().GetQrCodeAsync(code.Code, Ct)); // b can't read it either

        var item = await ItemAsync(key.Pk, key.Sk);
        Assert.Equal((QrCodes.Active, DynamoKeys.TenantPartition(a.Tenant)), (item!["status"].S, item[DynamoKeys.TenantPk].S));
    }

    // ---------------------------------------------------------------- never reused (D6-22)

    [Fact]
    public async Task A_code_issued_before_is_never_issued_again_after_revocation_or_deletion()
    {
        host.Reset();
        var codes = new ScriptedCodes();
        using var api = new ApiFactory(db, s => s.AddSingleton<IQrCodeGenerator>(codes));
        var w = await WorldAsync(db, api);
        var first = (await (await CreateAsync(w.Owner, w, w.Downtown, "Table 1", "reuse-key-1")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        await w.Owner.SendAsync(HttpMethod.Post, $"/api/qr-codes/{first.Code}/revoke", w.Tenant);

        // Revoked: the same code (and a malformed one) come up first, a fresh one is used.
        codes.Next(first.Code, "too-short");
        var second = (await (await CreateAsync(w.Owner, w, w.Downtown, "Table 1", "reuse-key-2")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        Assert.NotEqual(first.Code, second.Code);
        Assert.Equal(0, codes.Pending);

        // The business is deleted: its items and files go, its codes' hashes stay and are never issued to anyone else.
        await SettleAsync(Worker, w.Tenant);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Deleting);
        await PurgeAsync(Worker, w.Tenant);
        Assert.Null(await ItemAsync(PublishingStore.QrKey(second.Code).Pk, "QR"));
        Assert.True(await IsReservedAsync(second.Code));

        var other = await WorldAsync(db, api);
        codes.Next(second.Code, first.Code);
        var third = (await (await CreateAsync(other.Owner, other, other.Downtown, "Table 1", "reuse-key-3")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        Assert.DoesNotContain(third.Code, new[] { first.Code, second.Code });

        // Only codes issued before: the request fails and stores nothing.
        codes.Next(first.Code, first.Code, second.Code, second.Code, third.Code);
        var exhausted = await CreateAsync(other.Owner, other, other.Downtown, "Table 2", "reuse-key-4");
        Assert.Equal(HttpStatusCode.InternalServerError, exhausted.StatusCode);
        Assert.Single((await other.Owner.GetJsonAsync<QrCodeListResponse>($"/api/locations/{other.Downtown}/qr-codes", other.Tenant)).Codes);
    }

    [Fact]
    public async Task Concurrent_creates_never_share_a_code_and_a_code_is_reserved_only_once()
    {
        host.Reset();
        // Four requests and the same first code for each: whoever loses the reservation draws at most four
        // used codes, fewer than the five attempts, so every request ends with a code of its own.
        var shared = new RandomQrCodeGenerator().NewCode();
        var codes = new ScriptedCodes();
        codes.Next([.. Enumerable.Repeat(shared, 4)]);
        using var api = new ApiFactory(db, s => s.AddSingleton<IQrCodeGenerator>(codes));
        var w = await WorldAsync(db, api);

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => CreateAsync(w.Owner, w, w.Downtown, $"Table {i}", $"parallel-key-{i}")));
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var created = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<QrCodeResponse>(Ct)));
        Assert.Equal(4, created.Select(c => c!.Code).Distinct().Count());
        Assert.Single(created, c => c!.Code == shared);

        // The registry itself: of many parallel reservations of one new code, exactly one succeeds.
        var fresh = new RandomQrCodeGenerator().NewCode();
        var registry = Worker.Services.GetRequiredService<IQrCodeRegistry>();
        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Task.Run(() => registry.TryReserveAsync(fresh, Ct), Ct)));
        Assert.Single(results, r => r);
    }

    [Fact]
    public async Task The_application_can_only_add_to_the_registry_never_read_or_remove()
    {
        var code = new RandomQrCodeGenerator().NewCode();
        Assert.True(await Worker.Services.GetRequiredService<IQrCodeRegistry>().TryReserveAsync(code, Ct));
        Assert.False(await Worker.Services.GetRequiredService<IQrCodeRegistry>().TryReserveAsync(code, Ct));
        foreach (var (connection, sql) in new[]
        {
            (db.App(), "SELECT count(*) FROM publishing.qr_code_hashes"),
            (db.App(), "DELETE FROM publishing.qr_code_hashes"),
            (db.App(), "UPDATE publishing.qr_code_hashes SET reserved_at = now()"),
            (db.PlatformConnectionString, "DELETE FROM publishing.qr_code_hashes"),
        })
        {
            var denied = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Sql.ExecuteAsync(connection, sql));
            Assert.Equal(Npgsql.PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }

        Assert.True(await IsReservedAsync(code));
    }

    // ---------------------------------------------------------------- guests: suspension, deactivation, deletion

    [Fact]
    public async Task Suspension_and_deactivation_keep_the_files_and_the_manifest_tells_guests()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown);
        await RequestAsync(w, menu.Id);
        var code = (await (await CreateAsync(w.Owner, w, w.Downtown, "Table 2", "guest-key-1")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        await SettleAsync(Worker, w.Tenant);
        var before = (await JsonAsync(PublicRouteStorage.QrKey(code.Code)))!.ToJsonString();

        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(before, (await JsonAsync(PublicRouteStorage.QrKey(code.Code)))!.ToJsonString());
        Assert.Equal(ManifestDocument.Unavailable, (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Status);

        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Active);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Put, $"/api/locations/{w.Downtown}", w.Tenant, new { status = "inactive" })).StatusCode);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(before, (await JsonAsync(PublicRouteStorage.QrKey(code.Code)))!.ToJsonString());
        Assert.Equal(ManifestDocument.Unavailable, (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Status); // deactivated: guests see it closed
        Assert.Equal([QrCodes.Active], (await w.Owner.GetJsonAsync<QrCodeListResponse>($"/api/locations/{w.Downtown}/qr-codes", w.Tenant)).Codes.Select(c => c.Status));

        Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Put, $"/api/locations/{w.Downtown}", w.Tenant, new { status = "active" })).StatusCode);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal([menu.Id.ToString("D")], (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json["menus"]!.AsArray().Select(m => m!["menuId"]!.GetValue<string>()));
        Assert.Equal(before, (await JsonAsync(PublicRouteStorage.QrKey(code.Code)))!.ToJsonString()); // nothing to redo
    }

    [Fact]
    public async Task Deleting_a_business_removes_its_codes_and_files_and_leaves_another_business_alone()
    {
        host.Reset();
        var gone = await WorldAsync(db, host.Api);
        var kept = await WorldAsync(db, host.Api);
        var goneCode = (await (await CreateAsync(gone.Owner, gone, gone.Downtown, "Table 1", "delete-key-1")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        var keptCode = (await (await CreateAsync(kept.Owner, kept, kept.Downtown, "Table 1", "delete-key-2")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        await SettleAsync(Worker, gone.Tenant);
        await SettleAsync(Worker, kept.Tenant);
        var goneRoute = PublicRouteStorage.RouteKey(await TenantSlugAsync(gone), "downtown");
        Assert.NotNull(await JsonAsync(goneRoute));

        await TestDb.SetTenantStatusAsync(db, gone.Tenant, TenantStatuses.Deleting);
        await PurgeAsync(Worker, gone.Tenant);

        Assert.Empty(await VersionsAsync(PublicRouteStorage.QrKey(goneCode.Code))); // every version, no delete marker left
        Assert.Empty(await VersionsAsync(goneRoute));
        Assert.Null(await ItemAsync(PublishingStore.QrKey(goneCode.Code).Pk, "QR"));
        Assert.True(await IsReservedAsync(goneCode.Code));

        // A projection message that arrives after the purge writes nothing.
        await Worker.EnqueueAsync(gone.Tenant, new MenuX.Infrastructure.Messaging.OutboundMessage(
            MenuX.Infrastructure.Messaging.QueueNames.Publishing, PublishingStore.MessagePublicRouteProject, gone.Tenant,
            new PublicRouteProjectMessage(PublishingStore.ProjectQr, goneCode.Code)));
        await Worker.DrainAsync(MenuX.Infrastructure.Messaging.QueueNames.Publishing);
        Assert.Empty(await VersionsAsync(PublicRouteStorage.QrKey(goneCode.Code)));

        Assert.NotNull(await JsonAsync(PublicRouteStorage.QrKey(keptCode.Code)));
        Assert.Equal(QrCodes.Active, (await ItemAsync(PublishingStore.QrKey(keptCode.Code).Pk, "QR"))!["status"].S);
    }

    // ---------------------------------------------------------------- projection order and repair (groups 4, 5)

    [Fact]
    public async Task A_late_or_out_of_order_projection_never_leaves_an_older_file()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var code = (await (await CreateAsync(w.Owner, w, w.Downtown, "Table 7", "order-key-1")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        await w.Owner.SendAsync(HttpMethod.Post, $"/api/qr-codes/{code.Code}/revoke", w.Tenant); // both messages wait; the create's first
        var key = PublishingStore.QrKey(code.Code);

        await using (var scope = PlatformTenantScope.Create(Worker.Services.GetRequiredService<IServiceScopeFactory>(), w.Tenant))
        {
            // The clear is tied to the revision written: an older write can't mark a newer change done.
            Assert.False(await scope.ServiceProvider.GetRequiredService<PublishingStore>().TryCompleteProjectionAsync(key, 1, Ct));
        }

        await SettleAsync(Worker, w.Tenant);
        Assert.Equal("""{"status":"revoked"}""", (await JsonAsync(PublicRouteStorage.QrKey(code.Code)))!.ToJsonString());

        // A stale write that lands late, then the old create message delivered again: the file ends revoked.
        await PutAsync(PublicRouteStorage.QrKey(code.Code), """{"status":"active"}""");
        await Worker.EnqueueAsync(w.Tenant, new MenuX.Infrastructure.Messaging.OutboundMessage(
            MenuX.Infrastructure.Messaging.QueueNames.Publishing, PublishingStore.MessagePublicRouteProject, w.Tenant,
            new PublicRouteProjectMessage(PublishingStore.ProjectQr, code.Code)));
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal("""{"status":"revoked"}""", (await JsonAsync(PublicRouteStorage.QrKey(code.Code)))!.ToJsonString());
        Assert.Null((await ItemAsync(key.Pk, key.Sk))!.GetValueOrDefault(DynamoKeys.Gsi2Pk));
    }

    [Fact]
    public async Task A_lost_projection_message_is_repaired_by_the_reconciler()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var code = (await (await CreateAsync(w.Owner, w, w.Airport, "Lounge", "lost-key-1")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        await SettleAsync(Worker, w.Tenant);
        var file = PublicRouteStorage.QrKey(code.Code);
        var expected = (await JsonAsync(file))!.ToJsonString();

        // Pending, with its message lost: the file is gone and nothing will write it.
        await LocalStackFixture.Current.S3.DeleteObjectAsync(ManifestLab.Bucket, file, Ct);
        await using (var scope = PlatformTenantScope.Create(Worker.Services.GetRequiredService<IServiceScopeFactory>(), w.Tenant))
        {
            var writer = scope.ServiceProvider.GetRequiredService<DynamoItemWriter>();
            await writer.ExecuteAsync(writer.Update(PublishingTable.Name, PublishingStore.QrKey(code.Code), new DynamoUpdate()
                .Set(DynamoKeys.Gsi2Pk, new(PublishingStore.ProjectionWorkPartition))
                .Set(DynamoKeys.Gsi2Sk, new($"{host.Clock.GetUtcNow().UtcDateTime:O}#{w.Tenant:D}"))), Ct);
        }

        var reconciler = Worker.Services.GetRequiredService<PublishingReconciler>();
        Assert.Equal(0, (await reconciler.RunOnceAsync(t => t == w.Tenant, Ct)).StuckProjections); // not stuck yet
        host.Clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(1, (await reconciler.RunOnceAsync(t => t == w.Tenant, Ct)).StuckProjections);
        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(expected, (await JsonAsync(file))!.ToJsonString());
        Assert.Equal(0, (await reconciler.RunOnceAsync(t => t == w.Tenant, Ct)).StuckProjections);
    }

    [Fact]
    public async Task Rebuilding_recreates_the_qr_and_route_files_exactly()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var active = (await (await CreateAsync(w.Owner, w, w.Downtown, "Table 1", "rebuild-key-1")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        var revoked = (await (await CreateAsync(w.Owner, w, w.Airport, "Table 2", "rebuild-key-2")).Content.ReadFromJsonAsync<QrCodeResponse>(Ct))!;
        await w.Owner.SendAsync(HttpMethod.Post, $"/api/qr-codes/{revoked.Code}/revoke", w.Tenant);
        await SettleAsync(Worker, w.Tenant);
        var slug = await TenantSlugAsync(w);
        string[] files = [PublicRouteStorage.QrKey(active.Code), PublicRouteStorage.QrKey(revoked.Code), PublicRouteStorage.RouteKey(slug, "downtown"), PublicRouteStorage.RouteKey(slug, "airport")];
        var before = new List<string>();
        foreach (var file in files)
        {
            before.Add((await JsonAsync(file))!.ToJsonString());
            await LocalStackFixture.Current.S3.DeleteObjectAsync(ManifestLab.Bucket, file, Ct);
        }

        var result = await Worker.Services.GetRequiredService<PublicFilesRebuild>().RunAsync(w.Tenant, Ct);
        Assert.Equal(4, result.RouteFiles);
        await SettleAsync(Worker, w.Tenant);
        var after = new List<string>();
        foreach (var file in files)
        {
            after.Add((await JsonAsync(file))!.ToJsonString());
        }

        Assert.Equal(before, after);
    }

    // ---------------------------------------------------------------- helpers

    private static Task<HttpResponseMessage> CreateAsync(ApiClient member, PublishWorld w, Guid location, string name, string key) =>
        member.SendAsync(HttpMethod.Post, $"/api/locations/{location}/qr-codes", w.Tenant, new { name },
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = key });

    private async Task<string> TenantSlugAsync(PublishWorld w) =>
        await Sql.ScalarAsync<string>(db.AdminConnectionString, "SELECT slug::text FROM tenancy.tenants WHERE id = @t", ("t", w.Tenant));

    private async Task<bool> IsReservedAsync(string code) =>
        await Sql.ScalarAsync<long>(db.AdminConnectionString, "SELECT count(*) FROM publishing.qr_code_hashes WHERE code_hash = @h", ("h", QrCodes.Hash(code))) == 1;

    private async Task<long> RegistryCountAsync() =>
        await Sql.ScalarAsync<long>(db.AdminConnectionString, "SELECT count(*) FROM publishing.qr_code_hashes");

    private async Task<string[]> RegistryColumnsAsync() =>
        (await Sql.ScalarAsync<string>(db.AdminConnectionString,
            "SELECT string_agg(column_name, ',' ORDER BY column_name) FROM information_schema.columns WHERE table_schema = 'publishing' AND table_name = 'qr_code_hashes'"))
        .Split(',');

    private static async Task<JsonNode?> JsonAsync(string key)
    {
        try
        {
            using var response = await LocalStackFixture.Current.S3.GetObjectAsync(ManifestLab.Bucket, key, Ct);
            return await JsonNode.ParseAsync(response.ResponseStream, cancellationToken: Ct);
        }
        catch (Amazon.S3.AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static Task<GetObjectMetadataResponse> MetadataAsync(string key) =>
        LocalStackFixture.Current.S3.GetObjectMetadataAsync(ManifestLab.Bucket, key, Ct);

    private static Task<PutObjectResponse> PutAsync(string key, string content) =>
        LocalStackFixture.Current.S3.PutObjectAsync(new PutObjectRequest { BucketName = ManifestLab.Bucket, Key = key, ContentBody = content }, Ct);

    private static async Task<List<S3ObjectVersion>> VersionsAsync(string key)
    {
        var response = await LocalStackFixture.Current.S3.ListVersionsAsync(new ListVersionsRequest { BucketName = ManifestLab.Bucket, Prefix = key }, Ct);
        return [.. (response.Versions ?? []).Where(v => v.Key == key)];
    }

    /// <summary>Reads a QR image with an independent decoder (ZXing), as a phone would.</summary>
    private static string Decode(byte[] png)
    {
        using var bitmap = SKBitmap.Decode(png);
        var gray = new byte[bitmap.Width * bitmap.Height];
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                var c = bitmap.GetPixel(x, y);
                gray[(y * bitmap.Width) + x] = (byte)((c.Red + c.Green + c.Blue) / 3);
            }
        }

        var source = new RGBLuminanceSource(gray, bitmap.Width, bitmap.Height, RGBLuminanceSource.BitmapFormat.Gray8);
        return new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(source)))?.Text
            ?? throw new InvalidOperationException("The image is not a readable QR code.");
    }

    /// <summary>Hands out scripted codes first (thread-safe), then random ones.</summary>
    private sealed class ScriptedCodes : IQrCodeGenerator
    {
        private readonly ConcurrentQueue<string> _next = new();
        private readonly RandomQrCodeGenerator _random = new();

        public int Pending => _next.Count;

        public void Next(params string[] codes)
        {
            foreach (var code in codes)
            {
                _next.Enqueue(code);
            }
        }

        public string NewCode() => _next.TryDequeue(out var code) ? code : _random.NewCode();
    }
}
