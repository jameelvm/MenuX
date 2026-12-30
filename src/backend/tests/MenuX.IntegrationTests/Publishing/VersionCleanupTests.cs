using System.Net;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Host.Migrator;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing.Application;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Endpoints;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>The rule of D5-5 and D8-10: live, latest ten and age, each on its own protects a version.</summary>
public sealed class VersionRetentionTests
{
    private static readonly DateTimeOffset Now = new(2028, 3, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Only_versions_that_are_old_and_outside_the_latest_ten_and_not_live_expire()
    {
        // 15 versions: 1–8 are 13 months old, 9–15 are one month old. Ten latest: 6–15.
        var versions = Enumerable.Range(1, 15).Select(n => Version(n, Now.AddMonths(n <= 8 ? -13 : -1))).ToList();
        Assert.Equal([1, 2, 3, 4, 5], Numbers(VersionRetention.Expired(versions, Pointer(15), 12, Now)));
        Assert.Equal([1, 3, 4, 5], Numbers(VersionRetention.Expired(versions, Pointer(2), 12, Now))); // the live one never
        Assert.Empty(VersionRetention.Expired(versions, Pointer(15), 14, Now));
        Assert.Empty(VersionRetention.Expired(versions[5..], Pointer(15), 3, Now)); // only ten: all stay
    }

    [Fact]
    public void The_age_is_exact_and_never_below_the_lowest_age()
    {
        var at = Now.AddMonths(-12);
        Assert.False(VersionRetention.IsOlderThan(Version(1, at), 12, Now));
        Assert.True(VersionRetention.IsOlderThan(Version(1, at.AddSeconds(-1)), 12, Now));
        Assert.False(VersionRetention.IsOlderThan(Version(1, Now.AddMonths(-2)), 0, Now)); // even if a wrong age got here
    }

    [Fact]
    public void A_file_goes_after_the_grace_period_and_only_if_nothing_kept_has_it()
    {
        PublishedVersion Purged(long n, string key, int days) => Version(n, Now.AddYears(-2)) with { SnapshotKey = key, PurgedAt = Now.AddDays(-days) };
        var versions = new[]
        {
            Purged(1, "gone", 7), Purged(2, "too-soon", 6), Purged(3, "restored", 30), Purged(4, "offline", 30),
            Purged(5, "done", 30) with { SnapshotRemoved = true }, Version(6, Now) with { SnapshotKey = "restored" },
        };
        Assert.Equal([1], Numbers(VersionRetention.Removable(versions, Pointer(7) with { SnapshotKey = "offline" }, Now)));
    }

    private static List<long> Numbers(IEnumerable<PublishedVersion> versions) => [.. versions.Select(v => v.PublishNumber).Order()];

    private static PublishedVersion Version(long number, DateTimeOffset at) =>
        new(number, $"key-{number}", $"sum-{number}", 1, 0, [], null, 1, at, Guid.Empty, Guid.Empty);

    private static PublicationPointer Pointer(long number) =>
        new(Guid.Empty, PointerStatuses.Live, number, number, $"key-{number}", $"sum-{number}", 1, 0, 1, [], null, Now, Guid.Empty, Guid.Empty);
}

/// <summary>
/// Cleanup of old menu versions (slice 8e-7; D5-5, D7-10, D8-10). Protected (doc 10 §12.2 items 1, 3, 4 and 8): what is live
/// or can be restored never loses its file or photos, also against a publish, restore or crash at the same moment; only Super
/// Admins see and change the settings.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class VersionCleanupTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>, IAsyncDisposable
{
    private const string Url = "/api/platform/version-cleanup";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<Guid> _tenants = [];

    private WorkerHarness Worker => host.Worker;

    public async ValueTask DisposeAsync()
    {
        host.Reset();
        await SettingsAsync(enabled: true, age: 12);
        foreach (var tenant in _tenants)
        {
            await PurgeAsync(Worker, tenant);
        }
    }

    // ---------------------------------------------------------------- the cleanup

    [Fact]
    public async Task Old_versions_lose_their_restore_first_and_their_file_a_week_later_and_guests_notice_nothing()
    {
        var (w, menu) = await VersionsAsync(12);
        await SettleAsync(Worker, w.Tenant);
        var manifest = (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json.ToJsonString();
        Assert.False(await RunAsync(w, afterDays: 300)); // nothing is a year old: no message at all
        Assert.True(await RunAsync(w, afterDays: 100));

        var list = (await ListAsync(w, menu)).ToDictionary(v => v.PublishNumber);
        Assert.Equal(12, list.Count); // the history itself stays
        Assert.Equal([1L, 2L], list.Values.Where(v => !v.CanBeRestored).Select(v => v.PublishNumber).Order());
        Assert.Equal(12, await FilesAsync(w));

        // A restore is refused and changes nothing.
        var before = (await ItemsAsync(w.Tenant)).Keys.Order().ToList();
        var refused = await SendAsync(w.Owner, w, menu.Id, "rollback", PublishRequestTests.NewKey(), 1, 12);
        Assert.Equal((HttpStatusCode.Conflict, "version_cleaned_up"), (refused.StatusCode, await CodeAsync(refused)));
        Assert.Equal(before, (await ItemsAsync(w.Tenant)).Keys.Order());

        Assert.False(await RunAsync(w, afterDays: 6));
        Assert.Equal(12, await FilesAsync(w));
        Assert.True(await RunAsync(w, afterDays: 2));
        Assert.Equal(10, await FilesAsync(w));
        Assert.False(await RunAsync(w, afterDays: 2)); // done: nothing is asked for again
        Assert.Null(await ItemAsync(MenuPk(w.Tenant, menu.Id), "ACTIVEJOB"));

        Assert.Equal(manifest, (await ManifestLab.FileAsync(w.Tenant, w.Downtown))!.Json.ToJsonString());
        Assert.Empty((await Worker.Services.GetRequiredService<SnapshotGuard>().CheckAsync(t => t == w.Tenant, Ct)).Missing);

        // The oldest kept version still works.
        var restore = await RequestRollbackAsync(w, menu.Id, 3);
        await RunJobAsync(Worker, w.Tenant, menu.Id, restore.JobId);
        Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, restore.JobId)).Status);
    }

    [Fact]
    public async Task A_restored_old_version_keeps_the_file_it_shares()
    {
        var (w, menu) = await VersionsAsync(11);
        var restore = await RequestRollbackAsync(w, menu.Id, 1);
        await RunJobAsync(Worker, w.Tenant, menu.Id, restore.JobId); // 12 = the content of 1
        await RunAsync(w, afterDays: 400);
        Assert.Equal([1L, 2L], (await ListAsync(w, menu)).Where(v => !v.CanBeRestored).Select(v => v.PublishNumber).Order());
        await RunAsync(w, afterDays: 8);
        Assert.Equal(10, await FilesAsync(w)); // only the file of 2 is gone
        Assert.Empty((await Worker.Services.GetRequiredService<SnapshotGuard>().CheckAsync(t => t == w.Tenant, Ct)).Missing);
        Assert.False(await RunAsync(w, afterDays: 2)); // 1 isn't asked for every day
    }

    [Fact]
    public async Task A_restore_that_was_requested_first_wins()
    {
        var (w, menu) = await VersionsAsync(12);
        var restore = await RequestRollbackAsync(w, menu.Id, 1);
        Assert.True(await RunAsync(w, afterDays: 400));
        Assert.All(await ListAsync(w, menu), v => Assert.True(v.CanBeRestored)); // the menu has a job: tomorrow
        await RunJobAsync(Worker, w.Tenant, menu.Id, restore.JobId);
        Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, restore.JobId)).Status);
    }

    [Fact]
    public async Task A_restore_whose_check_was_just_before_the_cleanup_fails_and_changes_nothing()
    {
        var (w, menu) = await VersionsAsync(12);
        await RunAsync(w, afterDays: 400); // 1 is cleaned up; the request below passed its check before that
        var job = new PublishJob(Guid.CreateVersion7(), menu.Id, JobTypes.Rollback, JobStatuses.Requested, null, null, 12, null, null, 0, [], null, [], null,
            w.Owner.UserId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
        await InStoreAsync(w.Tenant, async s =>
        {
            await s.RequestJobAsync(job, PublishRequestTests.NewKey(), "hash", null, DateTimeOffset.UtcNow, Ct);
            return true;
        });
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.Id);
        var ended = await JobAsync(w, menu.Id, job.Id);
        Assert.Equal((JobStatuses.Failed, PublishErrorCodes.VersionUnavailable), (ended.Status, ended.Errors.Single().Code));
        Assert.Equal(12, (await PublicationAsync(w, menu.Id)).PublishNumber);
    }

    [Fact]
    public async Task While_files_are_deleted_nothing_can_be_published_and_the_same_content_can_come_back_afterwards()
    {
        var (w, menu) = await VersionsAsync(12);
        await RunAsync(w, afterDays: 400);

        // A worker that crashed after its lock: the owner is asked to try again, and sees no job.
        var lockId = Guid.NewGuid();
        Assert.True(await InStoreAsync(w.Tenant, s => s.TryLockForCleanupAsync(menu.Id, lockId, host.Clock.GetUtcNow(), Ct)));
        Assert.False(await InStoreAsync(w.Tenant, s => s.TryLockForCleanupAsync(menu.Id, Guid.NewGuid(), host.Clock.GetUtcNow(), Ct)));
        await RenameAsync(w, menu, "Name 1");
        var busy = await PublishRequestTests.PublishAsync(w.Owner, w.Tenant, menu.Id, PublishRequestTests.NewKey(), await DraftVersionAsync(w, menu.Id));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "publish_busy"), (busy.StatusCode, await CodeAsync(busy)));
        Assert.Null((await PublicationAsync(w, menu.Id)).ActiveJobId);

        // Its message comes again and finishes the work. With another message's lock nothing would happen.
        host.Clock.Advance(TimeSpan.FromDays(8));
        await HandleAsync(w, menu, Guid.NewGuid());
        Assert.Equal(12, await FilesAsync(w));
        await InStoreAsync(w.Tenant, s => s.TryReleaseLeftoverLockAsync(menu.Id, lockId, Ct));
        Assert.True(await InStoreAsync(w.Tenant, s => s.TryLockForCleanupAsync(menu.Id, lockId, host.Clock.GetUtcNow(), Ct)));
        await HandleAsync(w, menu, lockId);
        Assert.Equal(10, await FilesAsync(w));

        // Exactly the content of version 1 again: its file is written again.
        var job = await RequestAsync(w, menu.Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, job.JobId)).Status);
        var items = await ItemsAsync(w.Tenant);
        Assert.Equal(items[$"{MenuPk(w.Tenant, menu.Id)}|VER#0000000001"]["snapshotKey"].S, items[$"{MenuPk(w.Tenant, menu.Id)}|CURRENT"]["snapshotKey"].S);
        Assert.Equal(11, await FilesAsync(w));
        await SettleAsync(Worker, w.Tenant);
        Assert.Empty((await Worker.Services.GetRequiredService<SnapshotGuard>().CheckAsync(t => t == w.Tenant, Ct)).Missing);
    }

    [Fact]
    public async Task A_lock_that_nobody_finishes_is_released_by_the_reconciler()
    {
        var (w, menu) = await VersionsAsync(1);
        await InStoreAsync(w.Tenant, s => s.TryLockForCleanupAsync(menu.Id, Guid.NewGuid(), host.Clock.GetUtcNow(), Ct));
        host.Clock.Advance(PublishingReconciler.JobStuckAfter + TimeSpan.FromMinutes(1));
        Assert.Equal(1, (await Worker.Services.GetRequiredService<PublishingReconciler>().RunOnceAsync(t => t == w.Tenant, Ct)).LeftoverLocks);
        await RequestAsync(w, menu.Id);
    }

    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("a live menu", 2)]
    [InlineData("a version that can be restored", 2)]
    public async Task Photos_only_old_versions_used_leave_the_public_files_but_never_the_owners_library(string alsoUsedBy, int copiesLeft)
    {
        var w = await NewWorldAsync();
        var photo = await UploadPhotoAsync(Worker, w);
        var version = await SetPhotoAsync(w, w.Item1, photo);
        var menu = await MenuAsync(w, w.Downtown);
        await PublishAsync(w, menu);
        var other = await MenuAsync(w, w.Airport);
        if (copiesLeft > 0)
        {
            await PublishAsync(w, other);
        }

        await SettleAsync(Worker, w.Tenant); // copies are made for what is live
        await SetPhotoAsync(w, w.Item1, null, version);
        if (alsoUsedBy == "a version that can be restored")
        {
            await PublishAsync(w, other); // live without the photo now
        }

        for (var n = 2; n <= 11; n++)
        {
            await RenameAsync(w, menu, $"Name {n}");
            await PublishAsync(w, menu);
        }

        await SettleAsync(Worker, w.Tenant);
        Assert.Equal(2, await PhotosAsync(w));
        await RunAsync(w, afterDays: 400);
        Assert.Equal(2, await PhotosAsync(w));
        await RunAsync(w, afterDays: 8);
        Assert.Equal(copiesLeft, await PhotosAsync(w));
        Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Get, $"/api/media/{photo}", w.Tenant)).StatusCode);
    }

    [Fact]
    public async Task Nothing_happens_while_it_is_switched_off_or_the_business_is_being_deleted()
    {
        var (w, menu) = await VersionsAsync(12);
        await SettingsAsync(enabled: false, age: 12);
        Assert.False(await RunAsync(w, afterDays: 400));
        await HandleAsync(w, menu, Guid.NewGuid()); // a message sent before it was switched off
        Assert.All(await ListAsync(w, menu), v => Assert.True(v.CanBeRestored));
        Assert.Equal((2, 1), await CountAsync(12)); // still counted, for the Super Admin's page

        await SettingsAsync(enabled: true, age: 12);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Deleting);
        await HandleAsync(w, menu, Guid.NewGuid());
        Assert.DoesNotContain((await ItemsAsync(w.Tenant)).Values, i => i.ContainsKey("purgedAt"));
    }

    [Fact]
    public async Task The_counts_follow_the_age_and_the_worker_runs_once_a_day()
    {
        var (w, _) = await VersionsAsync(12);
        await SettingsAsync(enabled: true, age: 60);
        host.Clock.Advance(TimeSpan.FromDays(200));
        var sweep = Worker.Services.GetRequiredService<VersionCleanupSweep>();
        Assert.True(await sweep.RunIfDueAsync(t => t == w.Tenant, Ct));
        Assert.Equal([(2, 1), (2, 1), (0, 0), (0, 0)], [await CountAsync(3), await CountAsync(6), await CountAsync(7), await CountAsync(60)]);
        host.Clock.Advance(TimeSpan.FromHours(23));
        Assert.False(await sweep.RunIfDueAsync(t => t == w.Tenant, Ct));
        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.True(await sweep.RunIfDueAsync(t => t == w.Tenant, Ct));
    }

    // ---------------------------------------------------------------- the settings

    [Fact]
    public async Task A_super_admin_changes_the_settings_within_limits_and_every_change_is_recorded()
    {
        await SettingsAsync(enabled: true, age: 12);
        var email = $"super-{Guid.NewGuid():N}@example.test";
        var admin = await host.Api.SignInAsync("Sasha Support", email);
        Assert.Equal(0, await SuperAdminCommand.RunAsync(db.OwnerConnectionString, ["add", email], TextWriter.Null, Ct));
        var loaded = await admin.GetJsonAsync<JsonElement>(Url);
        Assert.Equal((true, 12, 3, 60, 10, 7), (loaded.GetProperty("enabled").GetBoolean(), Number(loaded, "ageMonths"), Number(loaded, "minAgeMonths"),
            Number(loaded, "maxAgeMonths"), Number(loaded, "keepLatest"), Number(loaded, "graceDays")));
        var version = loaded.GetProperty("version").GetInt64();
        var history = loaded.GetProperty("history").GetArrayLength();

        foreach (var bad in new object?[]
        {
            null, new { enabled = true, ageMonths = 2, version }, new { enabled = true, ageMonths = 0, version }, new { enabled = true, ageMonths = 61, version },
            new { ageMonths = 6, version }, new { enabled = true, ageMonths = 6 },
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(HttpMethod.Put, Url, body: bad ?? new { })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(HttpMethod.Put, Url, body: new { enabled = true, ageMonths = 12, version })).StatusCode); // no change
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(HttpMethod.Put, Url, body: new { enabled = false, ageMonths = 6, version })).StatusCode);
        var stale = await admin.SendAsync(HttpMethod.Put, Url, body: new { enabled = true, ageMonths = 3, version });
        Assert.Equal((HttpStatusCode.Conflict, "version_conflict"), (stale.StatusCode, await CodeAsync(stale)));

        var saved = await admin.GetJsonAsync<JsonElement>(Url);
        Assert.Equal((false, 6, history + 1), (saved.GetProperty("enabled").GetBoolean(), Number(saved, "ageMonths"), saved.GetProperty("history").GetArrayLength()));
        var change = saved.GetProperty("history")[0];
        Assert.Equal(("Sasha Support", true, false, 12, 6), (change.GetProperty("by").GetString(), change.GetProperty("oldEnabled").GetBoolean(),
            change.GetProperty("newEnabled").GetBoolean(), Number(change, "oldAgeMonths"), Number(change, "newAgeMonths")));
    }

    [Fact]
    public async Task Nobody_else_can_read_or_change_the_settings_not_even_in_the_database()
    {
        await SettingsAsync(enabled: true, age: 12);
        var owner = await host.Api.SignInAsync("cleanup-owner");
        await owner.CreateTenantAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await owner.SendAsync(HttpMethod.Get, Url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.SendAsync(HttpMethod.Put, Url, body: new { enabled = false, ageMonths = 3, version = 1 })).StatusCode);
        foreach (var (connection, sql) in new[]
        {
            (db.App(), "SELECT * FROM publishing.version_cleanup_settings"),
            (db.App(), "UPDATE publishing.version_cleanup_settings SET age_months = 3"),
            (db.App(), "SELECT * FROM publishing.super_admin_version_cleanup()"),
            (db.App(), "SELECT publishing.super_admin_set_version_cleanup(true, 3, 1)"),
            (db.PlatformConnectionString, "UPDATE publishing.version_cleanup_settings SET age_months = 3"),
        })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => Sql.ExecuteAsync(connection, sql));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }

        var tooLow = await Assert.ThrowsAsync<PostgresException>(() => Sql.ExecuteAsync(db.AdminConnectionString, "UPDATE publishing.version_cleanup_settings SET age_months = 2"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, tooLow.SqlState);
    }

    // ---------------------------------------------------------------- helpers

    private async Task<PublishWorld> NewWorldAsync()
    {
        host.Reset();
        await SettingsAsync(enabled: true, age: 12);
        var w = await WorldAsync(db, host.Api);
        _tenants.Add(w.Tenant);
        return w;
    }

    /// <summary>One menu, published <paramref name="count"/> times as "Name 1", "Name 2", …</summary>
    private async Task<(PublishWorld W, RouteMenu Menu)> VersionsAsync(int count)
    {
        var w = await NewWorldAsync();
        var menu = await MenuAsync(w, w.Downtown);
        for (var n = 1; n <= count; n++)
        {
            await RenameAsync(w, menu, $"Name {n}");
            await PublishAsync(w, menu);
        }

        return (w, menu);
    }

    private async Task PublishAsync(PublishWorld w, RouteMenu menu)
    {
        var job = await RequestAsync(w, menu.Id);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, job.JobId)).Status);
    }

    /// <summary>The daily pass that many days later, and the messages it sent; true if there were any.</summary>
    private async Task<bool> RunAsync(PublishWorld w, int afterDays)
    {
        host.Clock.Advance(TimeSpan.FromDays(afterDays));
        await Sql.ExecuteAsync(db.AdminConnectionString, "UPDATE publishing.version_cleanup_settings SET last_run_at = NULL"); // other tests' clocks
        var before = await RequestsAsync(w);
        Assert.True(await Worker.Services.GetRequiredService<VersionCleanupSweep>().RunIfDueAsync(t => t == w.Tenant, Ct));
        var requested = (await RequestsAsync(w)).Except(before).ToList();
        foreach (var message in requested)
        {
            await InTenantAsync(w.Tenant, async sp =>
            {
                await Handler(sp).HandleAsync(message, Ct);
                return true;
            });
        }

        return requested.Count > 0;
    }

    private static async Task<List<InboundMessage>> RequestsAsync(PublishWorld w) =>
        [.. (await ItemsAsync(w.Tenant)).Values
            .Where(i => i.TryGetValue("type", out var type) && type.S == PublishingStore.MessageVersionCleanup)
            .Select(i => new InboundMessage(Guid.Parse(i["messageId"].S), QueueNames.Publishing, PublishingStore.MessageVersionCleanup, w.Tenant, i["payload"].S, 1))];

    private Task<bool> HandleAsync(PublishWorld w, RouteMenu menu, Guid messageId) => InTenantAsync(w.Tenant, async sp =>
    {
        await Handler(sp).HandleAsync(new InboundMessage(messageId, QueueNames.Publishing, PublishingStore.MessageVersionCleanup, w.Tenant,
            JsonSerializer.Serialize(new VersionCleanupMessage(menu.Id), JsonSerializerOptions.Web), 1), Ct);
        return true;
    });

    private IMessageHandler Handler(IServiceProvider scope) => (IMessageHandler)scope.GetRequiredService(
        Worker.Services.GetRequiredService<MessageHandlerRegistry>().For(QueueNames.Publishing, PublishingStore.MessageVersionCleanup).Single().HandlerType);

    private Task<T> InTenantAsync<T>(Guid tenant, Func<IServiceProvider, Task<T>> action) => new ManifestLab(Worker, db).InTenantAsync(tenant, action);

    private Task<T> InStoreAsync<T>(Guid tenant, Func<PublishingStore, Task<T>> action) =>
        InTenantAsync(tenant, sp => action(sp.GetRequiredService<PublishingStore>()));

    private Task SettingsAsync(bool enabled, int age) => Sql.ExecuteAsync(db.AdminConnectionString,
        "UPDATE publishing.version_cleanup_settings SET enabled = @e, age_months = @a, last_run_at = NULL", ("e", enabled), ("a", age));

    private async Task<(int Versions, int Businesses)> CountAsync(int age) =>
        (await Sql.ScalarAsync<int>(db.AdminConnectionString, "SELECT versions FROM publishing.version_cleanup_counts WHERE age_months = @a", ("a", age)),
            await Sql.ScalarAsync<int>(db.AdminConnectionString, "SELECT businesses FROM publishing.version_cleanup_counts WHERE age_months = @a", ("a", age)));

    private static async Task<IReadOnlyList<PublishedVersionResponse>> ListAsync(PublishWorld w, RouteMenu menu) =>
        (await w.Owner.GetJsonAsync<PublishedVersionListResponse>($"/api/menus/{menu.Id}/versions", w.Tenant)).Versions;

    private static async Task RenameAsync(PublishWorld w, RouteMenu menu, string name) => Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(
        HttpMethod.Put, $"/api/menus/{menu.Id}", w.Tenant, new { name = MenuChangeRoutes.Text(name), draftVersion = await DraftVersionAsync(w, menu.Id) })).StatusCode);

    private static async Task<long> SetPhotoAsync(PublishWorld w, Guid item, Guid? photo, long version = 1)
    {
        var response = await w.Owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{item}", w.Tenant, CatalogBodies.Item("Pizza", version: version, imageAssetId: photo));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("version").GetInt64();
    }

    private static Task<int> FilesAsync(PublishWorld w) => ObjectsAsync($"{SnapshotStorage.TenantPrefix(w.Tenant)}snapshots/");

    private static Task<int> PhotosAsync(PublishWorld w) => ObjectsAsync(PhotoStorage.TenantPrefix(w.Tenant));

    private static async Task<int> ObjectsAsync(string prefix) => (await LocalStackFixture.Current.S3.ListObjectsV2Async(
        new ListObjectsV2Request { BucketName = ManifestLab.Bucket, Prefix = prefix }, Ct)).S3Objects?.Count ?? 0;

    private static int Number(JsonElement body, string name) => body.GetProperty(name).GetInt32();

    private static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
}
