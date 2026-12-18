using System.Net;
using System.Security.Cryptography;
using Amazon.DynamoDBv2.Model;
using Amazon.S3.Model;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Messaging;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing;
using MenuX.Publishing.Application;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// The PUBLISH job (doc 04 §4.1; ADR-10; D5-2, D5-10, D5-11, D5-13, D5-18). Protected (doc 10 §12.2 item 8): commit
/// end to end, UNCHANGED, SUPERSEDED, lease fencing token (takeover after expiry, none while valid, an expired worker
/// can't commit or update the job), attempts, crashes before and after the commit, uncertain commit outcome,
/// terminal redelivery, tenant fence outcomes, joined keys after completion, live-location scope.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class PublishWorkerTests(PostgresFixture db, PublishingHost host) : IClassFixture<PublishingHost>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WorkerHarness Worker => host.Worker;

    private async Task<(PublishWorld W, RouteMenu Menu)> SetUpAsync(params Guid[]? locations)
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        return (w, await MenuAsync(w, locations is { Length: > 0 } ? locations : [w.Downtown]));
    }

    // ---- the commit ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_publish_commits_pointer_version_index_snapshot_and_event_end_to_end()
    {
        host.Reset();
        var w = await WorldAsync(db, host.Api);
        var menu = await MenuAsync(w, w.Downtown, w.Airport);
        await DeliverEventsAsync(w); // the catalog events of the setup; delivered later they would (rightly) re-set the flag
        var job = await RequestAsync(w, menu.Id);

        // Through the real outbox relay and the publishing queue.
        await RelayDynamoUntilSentAsync(Worker, w.Tenant);
        await Worker.DrainAsync(QueueNames.Publishing);

        var done = await JobAsync(w, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Committed, 1L), (done.Status, done.PublishNumber));
        var items = await ItemsAsync(w.Tenant);
        var pk = MenuPk(w.Tenant, menu.Id);
        var current = items[$"{pk}|CURRENT"];
        Assert.Equal(("LIVE", "1", "1"), (current["status"].S, current["publishNumber"].N, current["pointerRevision"].N));
        Assert.Equal(menu.DraftVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), current["sourceDraftVersion"].N);
        Assert.True(items.ContainsKey($"{pk}|VER#0000000001"));
        Assert.False(items.ContainsKey($"{pk}|ACTIVEJOB"));
        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            Assert.Equal("1", items[$"{LocationPk(w.Tenant, location)}|PUB#{menu.Id:D}"]["publishNumber"].N);
        }

        // The snapshot: content-addressed, its name is the SHA-256 of its bytes.
        var key = current["snapshotKey"].S;
        Assert.Equal(SnapshotStorage.Key(w.Tenant, current["checksum"].S), key);
        using var obj = await localStackS3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = key }, Ct);
        using var buffer = new MemoryStream();
        await obj.ResponseStream.CopyToAsync(buffer, Ct);
        Assert.Equal(current["checksum"].S, Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray())));
        Assert.Equal(SnapshotStorage.ContentType, obj.Headers.ContentType);

        // The commit event reaches Menus: the flag clears (changeSeq matched).
        await RelayDynamoUntilSentAsync(Worker, w.Tenant);
        await Worker.DrainAsync(QueueNames.Events);
        Assert.False((await w.Owner.GetJsonAsync<MenuX.Menus.Endpoints.MenuDraftResponse>($"/api/menus/{menu.Id}", w.Tenant)).HasUnpublishedChanges);

        var publication = await PublicationAsync(w, menu.Id);
        Assert.Equal(("LIVE", (long?)1, (Guid?)null), (publication.Status, publication.PublishNumber, publication.ActiveJobId));
        var versions = await w.Owner.GetJsonAsync<MenuX.Publishing.Endpoints.PublishedVersionListResponse>($"/api/menus/{menu.Id}/versions", w.Tenant);
        Assert.Equal([1L], versions.Versions.Select(v => v.PublishNumber));
        Assert.Equal(1, versions.Versions[0].ItemCount);
    }

    [Fact]
    public async Task A_second_publish_moves_the_index_with_the_locations()
    {
        var (w, menu) = await SetUpAsync();
        await PublishNowAsync(w, menu.Id);
        var draft = await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", w.Tenant,
            new { locationIds = new[] { w.Airport }, draftVersion = await DraftVersionAsync(w, menu.Id) });
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);

        var job = await PublishNowAsync(w, menu.Id);
        Assert.Equal((JobStatuses.Committed, 2L), (job.Status, job.PublishNumber));
        var items = await ItemsAsync(w.Tenant);
        Assert.False(items.ContainsKey($"{LocationPk(w.Tenant, w.Downtown)}|PUB#{menu.Id:D}"));
        Assert.Equal(("2", "2"), (items[$"{LocationPk(w.Tenant, w.Airport)}|PUB#{menu.Id:D}"]["publishNumber"].N,
            items[$"{MenuPk(w.Tenant, menu.Id)}|CURRENT"]["pointerRevision"].N));
        var affected = items[$"{MenuPk(w.Tenant, menu.Id)}|JOB#{job.JobId:D}"]["affectedLocations"].L.Select(l => Guid.Parse(l.S)).Order();
        Assert.Equal(new[] { w.Downtown, w.Airport }.Order(), affected); // both manifests need a rebuild (5d)
    }

    // ---- UNCHANGED (D5-10) and SUPERSEDED -------------------------------------------------------------

    [Fact]
    public async Task Publishing_an_unchanged_draft_ends_UNCHANGED_without_a_new_version()
    {
        var (w, menu) = await SetUpAsync();
        await PublishNowAsync(w, menu.Id);
        var before = await ItemsAsync(w.Tenant);

        // A sold-out toggled on and off again: new draft versions, same content.
        await SoldOutAsync(w, menu, true);
        await SoldOutAsync(w, menu, false);
        var job = await PublishNowAsync(w, menu.Id);

        Assert.Equal((JobStatuses.Unchanged, 1L), (job.Status, job.PublishNumber));
        var after = await ItemsAsync(w.Tenant);
        var pk = MenuPk(w.Tenant, menu.Id);
        Assert.False(after.ContainsKey($"{pk}|VER#0000000002"));
        Assert.Equal(before[$"{pk}|CURRENT"]["pointerRevision"].N, after[$"{pk}|CURRENT"]["pointerRevision"].N);
        Assert.False(after.ContainsKey($"{pk}|ACTIVEJOB"));
        Assert.Single(after.Values, i => i["SK"].S.StartsWith("EVT#", StringComparison.Ordinal) && i["type"].S == MenuX.Publishing.Contracts.PublishingEvents.MenuPublishUnchanged);
    }

    [Fact]
    public async Task UNCHANGED_clears_the_flag_only_when_no_source_change_happened_during_the_build()
    {
        var (w, menu) = await SetUpAsync();
        var hidden = await HiddenPlacementAsync(w, menu); // item 2 placed hidden: catalog edits mark the menu, content stays
        await PublishNowAsync(w, menu.Id);
        await DeliverEventsAsync(w);

        // A catalog change lands after the job captured sourceChangeSeq: the outcome is UNCHANGED, but the
        // flag must stay set (D5-2).
        await SoldOutAsync(w, menu, true);
        await SoldOutAsync(w, menu, false);
        var job = await RequestAsync(w, menu.Id);
        host.Observer.OnStep = async (step, _) =>
        {
            if (step == PublishJobStep.AfterSourceRead)
            {
                host.Observer.OnStep = null;
                Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{hidden}", w.Tenant, CatalogBodies.Item("Fries+", version: 1))).StatusCode);
                await DeliverEventsAsync(w);
            }
        };
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal(JobStatuses.Unchanged, (await JobAsync(w, menu.Id, job.JobId)).Status);
        await DeliverEventsAsync(w);
        Assert.True(await FlagAsync(w, menu.Id));

        // Without a concurrent change the next UNCHANGED clears it.
        Assert.Equal(JobStatuses.Unchanged, (await PublishNowAsync(w, menu.Id)).Status);
        await DeliverEventsAsync(w);
        Assert.False(await FlagAsync(w, menu.Id));
    }

    [Fact]
    public async Task A_job_whose_draft_changed_before_the_build_is_SUPERSEDED_and_releases_the_lock()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        await SoldOutAsync(w, menu, true);

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal(JobStatuses.Superseded, (await JobAsync(w, menu.Id, job.JobId)).Status);
        var items = await ItemsAsync(w.Tenant);
        Assert.False(items.ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|ACTIVEJOB"));
        Assert.False(items.ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|CURRENT"));
        Assert.Equal(JobStatuses.Committed, (await PublishNowAsync(w, menu.Id)).Status); // the new draft can be published
    }

    [Fact]
    public async Task Validation_errors_fail_the_job_with_codes_and_release_the_lock()
    {
        var (w, menu) = await SetUpAsync();
        Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Post, $"/api/catalog/items/{w.Item1}/archive", w.Tenant, new { version = 1 })).StatusCode);

        var job = await PublishNowAsync(w, menu.Id);
        Assert.Equal(JobStatuses.Failed, job.Status);
        var error = Assert.Single(job.Errors);
        Assert.Equal((PublishErrorCodes.ItemArchived, (Guid?)w.Item1), (error.Code, error.ItemId));
        Assert.False((await ItemsAsync(w.Tenant)).ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|ACTIVEJOB"));
    }

    // ---- lease fencing token (D5-18) --------------------------------------------------------------------

    [Fact]
    public async Task No_takeover_while_the_lease_is_valid_and_the_message_is_retried_not_dropped()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        var paused = new TaskCompletionSource();
        var resume = new TaskCompletionSource();
        host.Observer.OnStep = async (step, _) =>
        {
            if (step == PublishJobStep.AfterSourceRead)
            {
                host.Observer.OnStep = null;
                paused.SetResult();
                await resume.Task;
            }
        };
        var first = RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // A duplicate delivery while the lease is valid: retried later (throws), never acknowledged as done.
        await Assert.ThrowsAsync<PublishRetryException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
        resume.SetResult();
        await first;
        var done = await JobAsync(w, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Committed, 1), (done.Status, done.Attempt));
    }

    [Fact]
    public async Task After_lease_expiry_another_worker_takes_over_and_the_expired_worker_can_neither_update_nor_commit()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        var paused = new TaskCompletionSource();
        var resume = new TaskCompletionSource();
        host.Observer.OnStep = async (step, _) =>
        {
            if (step == PublishJobStep.BeforeCommit)
            {
                host.Observer.OnStep = null;
                paused.SetResult();
                await resume.Task;
            }
        };
        var stale = RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var staleToken = (await ItemAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{job.JobId:D}"))!["leaseToken"].S;

        // The first worker stalls past its lease; a second claim takes over and commits.
        host.Clock.Advance(TimeSpan.FromMinutes(6));
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        var takenOver = (await ItemAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{job.JobId:D}"))!;
        Assert.Equal((JobStatuses.Committed, "2"), (takenOver["status"].S, takenOver["attempt"].N));
        Assert.NotEqual(staleToken, takenOver["leaseToken"].S);
        var before = await ItemsAsync(w.Tenant);

        // The stale worker resumes: its commit is refused by leaseToken = :mine; nothing changes.
        resume.SetResult();
        await stale;
        var after = await ItemsAsync(w.Tenant);
        Assert.Equal(Render(before), Render(after));
        Assert.False(after.ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|VER#0000000002"));
    }

    [Fact]
    public async Task An_expired_worker_cant_commit_while_the_new_owner_is_still_building()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        var stalePaused = new TaskCompletionSource();
        var staleResume = new TaskCompletionSource();
        var ownerPaused = new TaskCompletionSource();
        var ownerResume = new TaskCompletionSource();
        var calls = 0;
        host.Observer.OnStep = async (step, _) =>
        {
            if (step == PublishJobStep.BeforeCommit && Interlocked.Increment(ref calls) == 1)
            {
                stalePaused.SetResult();
                await staleResume.Task;
            }
            else if (step == PublishJobStep.AfterClaim && calls == 1)
            {
                ownerPaused.SetResult();
                await ownerResume.Task;
            }
        };

        // Worker A pauses just before its commit; its lease expires; worker B claims and is still BUILDING.
        var stale = RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await stalePaused.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        host.Clock.Advance(TimeSpan.FromMinutes(6));
        var owner = RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await ownerPaused.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // A resumes and tries to commit: the job is BUILDING, but not with A's token. Refused, nothing written.
        staleResume.SetResult();
        await stale;
        var items = await ItemsAsync(w.Tenant);
        Assert.False(items.ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|CURRENT"));
        Assert.Equal(JobStatuses.Building, items[$"{MenuPk(w.Tenant, menu.Id)}|JOB#{job.JobId:D}"]["status"].S);

        // B finishes and commits once.
        host.Observer.OnStep = null;
        ownerResume.SetResult();
        await owner;
        var done = await JobAsync(w, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Committed, 2, 1L), (done.Status, done.Attempt, done.PublishNumber));
    }

    [Fact]
    public async Task Every_job_write_after_the_claim_needs_the_current_lease_token()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        var paused = new TaskCompletionSource();
        var resume = new TaskCompletionSource();
        host.Observer.OnStep = async (step, _) =>
        {
            if (step == PublishJobStep.AfterClaim)
            {
                host.Observer.OnStep = null;
                paused.SetResult();
                await resume.Task;
            }
        };
        var stale = RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // Another claim after expiry; it pauses too, so the stale worker's next write (sourceChangeSeq) is the test.
        host.Clock.Advance(TimeSpan.FromMinutes(6));
        await SetAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{job.JobId:D}", "leaseToken", new("someone-else"));
        await SetAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{job.JobId:D}", "leaseUntil", N(host.Clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds()));
        resume.SetResult();
        await stale; // stops quietly: lease lost

        var item = (await ItemAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{job.JobId:D}"))!;
        Assert.Equal((JobStatuses.Building, "someone-else"), (item["status"].S, item["leaseToken"].S));
        Assert.False(item.ContainsKey("sourceChangeSeq")); // the stale worker's write was refused
        Assert.True((await ItemsAsync(w.Tenant)).ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|ACTIVEJOB"));
    }

    [Fact]
    public async Task A_job_fails_after_the_last_attempt_and_releases_the_lock()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        host.Observer.OnStep = (step, _) => step == PublishJobStep.AfterClaim ? throw new PublishRetryException("transient") : Task.CompletedTask;

        for (var attempt = 1; attempt < 5; attempt++)
        {
            await Assert.ThrowsAsync<PublishRetryException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
            var item = (await ItemAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{job.JobId:D}"))!;
            Assert.Equal((JobStatuses.Building, attempt.ToString(System.Globalization.CultureInfo.InvariantCulture), "0"),
                (item["status"].S, item["attempt"].N, item["leaseUntil"].N)); // lease given back for the retry
        }

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId); // fifth attempt: FAILED, acknowledged
        var failed = await JobAsync(w, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Failed, 5, PublishErrorCodes.AttemptsExhausted), (failed.Status, failed.Attempt, Assert.Single(failed.Errors).Code));
        Assert.False((await ItemsAsync(w.Tenant)).ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|ACTIVEJOB"));
    }

    // ---- crashes, uncertain outcomes, redelivery (D5-11) ------------------------------------------------

    [Fact]
    public async Task A_crash_before_the_commit_keeps_the_lease_and_the_next_claim_after_expiry_commits_once()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        host.Observer.OnStep = (step, _) => step == PublishJobStep.BeforeCommit ? throw new SimulatedCrashException() : Task.CompletedTask;
        await Assert.ThrowsAsync<SimulatedCrashException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
        host.Observer.OnStep = null;

        // The snapshot was stored, nothing committed, the lease is still held.
        Assert.False((await ItemsAsync(w.Tenant)).ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|CURRENT"));
        await Assert.ThrowsAsync<PublishRetryException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));

        // After expiry the next claim rebuilds the same snapshot (the PUT gets 412: already stored) and commits.
        host.Clock.Advance(TimeSpan.FromMinutes(6));
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        var done = await JobAsync(w, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Committed, 2), (done.Status, done.Attempt));
        Assert.Single((await ItemsAsync(w.Tenant)).Keys, k => k.Contains("|VER#", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_crash_after_the_commit_and_any_redelivery_of_a_finished_job_change_nothing()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        host.Observer.OnStep = (step, _) => step == PublishJobStep.AfterCommit ? throw new SimulatedCrashException() : Task.CompletedTask;
        await Assert.ThrowsAsync<SimulatedCrashException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
        host.Observer.OnStep = null;
        var before = await ItemsAsync(w.Tenant);
        Assert.Equal(JobStatuses.Committed, before[$"{MenuPk(w.Tenant, menu.Id)}|JOB#{job.JobId:D}"]["status"].S);

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal(Render(before), Render(await ItemsAsync(w.Tenant)));
    }

    [Fact]
    public async Task An_uncertain_commit_that_applied_is_recognised_by_re_reading_the_job()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        host.Commit.ThrowAfterApply = new TimeoutException("response lost");

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        var done = await JobAsync(w, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Committed, 1, 1L), (done.Status, done.Attempt, done.PublishNumber));
        Assert.Equal(1, host.Commit.Calls);
    }

    [Fact]
    public async Task An_uncertain_commit_that_did_not_apply_is_retried()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        host.Commit.ThrowBeforeApply = new TimeoutException("request lost");

        await Assert.ThrowsAsync<TimeoutException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
        Assert.False((await ItemsAsync(w.Tenant)).ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|CURRENT"));
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId); // lease was given back: claims at once
        Assert.Equal((JobStatuses.Committed, 2), ((await JobAsync(w, menu.Id, job.JobId)).Status, (await JobAsync(w, menu.Id, job.JobId)).Attempt));
    }

    [Fact]
    public async Task A_pointer_that_moved_is_compared_and_committed_once_more_then_the_job_fails()
    {
        var (w, menu) = await SetUpAsync();
        await PublishNowAsync(w, menu.Id);
        await SoldOutAsync(w, menu, true);

        // CURRENT moves once before the commit: the job re-reads it and commits against the new revision.
        var job = await RequestAsync(w, menu.Id);
        host.Commit.BeforeApply = () => SetAsync(MenuPk(w.Tenant, menu.Id), "CURRENT", "pointerRevision", N(7));
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal("8", (await ItemAsync(MenuPk(w.Tenant, menu.Id), "CURRENT"))!["pointerRevision"].N);
        Assert.Equal(JobStatuses.Committed, (await JobAsync(w, menu.Id, job.JobId)).Status);

        // It moves before both commits: FAILED publication_changed, the lock released.
        await SoldOutAsync(w, menu, false);
        job = await RequestAsync(w, menu.Id);
        var revision = 20;
        host.Observer.OnStep = (step, _) => step == PublishJobStep.BeforeCommit
            ? SetAsync(MenuPk(w.Tenant, menu.Id), "CURRENT", "pointerRevision", N(revision++))
            : Task.CompletedTask;
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        var failed = await JobAsync(w, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Failed, PublishErrorCodes.PublicationChanged), (failed.Status, Assert.Single(failed.Errors).Code));
        Assert.False((await ItemsAsync(w.Tenant)).ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|ACTIVEJOB"));
    }

    // ---- the tenant fence (D5-7, D5-13) ---------------------------------------------------------------

    [Fact]
    public async Task A_tenant_suspended_before_the_commit_fails_the_job_without_committing()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        host.Observer.OnStep = (step, _) => step == PublishJobStep.BeforeCommit
            ? TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended)
            : Task.CompletedTask;

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        var failed = await JobAsync(w, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Failed, PublishErrorCodes.TenantNotActive), (failed.Status, Assert.Single(failed.Errors).Code));
        var items = await ItemsAsync(w.Tenant);
        Assert.False(items.ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|CURRENT"));
        Assert.False(items.ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|ACTIVEJOB"));
        Assert.Equal(0, host.Commit.Calls);
    }

    [Fact]
    public async Task A_job_of_a_suspended_tenant_is_not_dropped_but_fails_and_releases_the_menu()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        await TestDb.SetTenantStatusAsync(db, w.Tenant, TenantStatuses.Suspended);

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal(JobStatuses.Failed, (await JobAsync(w, menu.Id, job.JobId)).Status);
        Assert.False((await ItemsAsync(w.Tenant)).ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|ACTIVEJOB"));
    }

    [Fact]
    public async Task An_unverifiable_tenant_status_never_commits_and_fails_after_the_last_attempt()
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        host.Tenancy.FenceUnverified = true;

        for (var attempt = 1; attempt < 5; attempt++)
        {
            await Assert.ThrowsAsync<PublishRetryException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
        }

        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        var failed = await JobAsync(w, menu.Id, job.JobId);
        Assert.Equal((JobStatuses.Failed, PublishErrorCodes.TenantStatusUnverified), (failed.Status, Assert.Single(failed.Errors).Code));
        Assert.False((await ItemsAsync(w.Tenant)).ContainsKey($"{MenuPk(w.Tenant, menu.Id)}|CURRENT"));
        Assert.Equal(0, host.Commit.Calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)] // the last attempt: the original message is spent, the new one still retries the re-check
    public async Task A_lost_lock_with_an_unwritable_re_check_keeps_retrying_the_re_check_after_the_commit(int committingAttempt)
    {
        var (w, menu) = await SetUpAsync();
        var job = await RequestAsync(w, menu.Id);
        await RelayDynamoUntilSentAsync(Worker, w.Tenant); // the original message leaves the outbox
        host.Tenancy.FenceUnverified = true;
        for (var attempt = 1; attempt < committingAttempt; attempt++)
        {
            await Assert.ThrowsAsync<PublishRetryException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
        }

        host.Tenancy.FenceUnverified = false;
        host.Tenancy.FenceLosesLock = true;
        host.Tenancy.RecheckFailures = 2;

        // The commit took effect; the re-check couldn't be written: acknowledged, with a new message for the re-check.
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        Assert.Equal(committingAttempt.ToString(System.Globalization.CultureInfo.InvariantCulture),
            (await ItemAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{job.JobId:D}"))!["attempt"].N);
        var retry = Assert.Single((await ItemsAsync(w.Tenant)).Values, i => i.ContainsKey("GSI2PK")
            && i["SK"].S.StartsWith("EVT#", StringComparison.Ordinal) && i["type"].S == PublishingStore.MessagePublishJobRequested);
        Assert.Contains(job.JobId.ToString("D"), retry["payload"].S, StringComparison.Ordinal);
        var item = (await ItemAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{job.JobId:D}"))!;
        Assert.Equal((JobStatuses.Committed, true), (item["status"].S, item["recheckPending"].BOOL == true));

        // Redelivery: the re-check fails again (retry), then succeeds and the mark is removed. No second commit.
        await Assert.ThrowsAnyAsync<Npgsql.NpgsqlException>(() => RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId));
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);
        item = (await ItemAsync(MenuPk(w.Tenant, menu.Id), $"JOB#{job.JobId:D}"))!;
        Assert.False(item.ContainsKey("recheckPending"));
        Assert.Equal(3, host.Tenancy.RecheckRequests);
        Assert.Equal(1, host.Commit.Calls);
        Assert.Equal(1L, await Sql.ScalarAsync<long>(db.AdminConnectionString,
            "SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t AND payload->>'recheckReason' = @r",
            ("t", w.Tenant), ("r", TenantFencedCommit.RecheckReason)));
    }

    // ---- idempotency and scope after completion ---------------------------------------------------------

    [Fact]
    public async Task Same_key_and_joined_key_retries_after_completion_return_the_same_job()
    {
        var (w, menu) = await SetUpAsync();
        var key = PublishRequestTests.NewKey();
        var joinedKey = PublishRequestTests.NewKey();
        var job = await RequestAsync(w, menu.Id, key: key);
        Assert.Equal(job.JobId, (await RequestAsync(w, menu.Id, w.Admin, joinedKey)).JobId);
        await RunJobAsync(Worker, w.Tenant, menu.Id, job.JobId);

        foreach (var (member, k) in new[] { (w.Owner, key), (w.Admin, joinedKey) })
        {
            var replay = await PublishRequestTests.PublishAsync(member, w.Tenant, menu.Id, k, menu.DraftVersion);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            var replayed = await PublishRequestTests.JobAsync(replay);
            Assert.Equal((job.JobId, JobStatuses.Committed), (replayed.JobId, replayed.Status));
        }
    }

    [Fact]
    public async Task Limited_members_cant_publish_a_menu_that_is_live_at_a_location_outside_their_scope()
    {
        var (w, menu) = await SetUpAsync();
        var draft = await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", w.Tenant,
            new { locationIds = new[] { w.Downtown, w.Airport }, draftVersion = await DraftVersionAsync(w, menu.Id) });
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        await PublishNowAsync(w, menu.Id); // live at downtown and airport
        draft = await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/locations", w.Tenant,
            new { locationIds = new[] { w.Downtown }, draftVersion = await DraftVersionAsync(w, menu.Id) });
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        var before = await PublishRequestTests.ItemsAsync(w.Tenant);

        // The draft is downtown only, but publishing would take it off the airport: refused.
        var refused = await PublishRequestTests.PublishAsync(w.DowntownAdmin, w.Tenant, menu.Id, PublishRequestTests.NewKey(), await DraftVersionAsync(w, menu.Id));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(before, await PublishRequestTests.ItemsAsync(w.Tenant));
        Assert.Equal(JobStatuses.Committed, (await PublishNowAsync(w, menu.Id, w.Admin)).Status);

        // Once it is live at downtown only, the downtown admin may publish it.
        await SoldOutAsync(w, menu, true);
        Assert.Equal(JobStatuses.Committed, (await PublishNowAsync(w, menu.Id, w.DowntownAdmin)).Status);
    }

    // ---- tenant deletion (doc 07 §7.3; TI-11) -----------------------------------------------------------

    [Fact]
    public async Task The_tenant_purge_removes_snapshots_and_publishing_items()
    {
        var (w, menu) = await SetUpAsync();
        await PublishNowAsync(w, menu.Id);
        var purge = Worker.Services.GetServices<ITenantDataPurge>().Single(p => p.ModuleKey == PublishingModule.PurgeModuleKey);
        Assert.NotEmpty(await SnapshotKeysAsync(w.Tenant));

        for (var pass = 0; pass < 20 && await purge.PurgeAsync(w.Tenant, Ct) > 0; pass++)
        {
        }

        Assert.Empty(await SnapshotKeysAsync(w.Tenant));
        Assert.Empty(await PublishRequestTests.RawItemsAsync(w.Tenant));
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    private static Amazon.S3.IAmazonS3 localStackS3 => LocalStackFixture.Current.S3;

    private static string Bucket => LocalStackFixture.S3Options.BucketName(PublishingTable.PublicDataBucket);

    private async Task<MenuX.Publishing.Endpoints.PublishJobResponse> PublishNowAsync(PublishWorld w, Guid menuId, ApiClient? member = null)
    {
        var job = await RequestAsync(w, menuId, member);
        await RunJobAsync(Worker, w.Tenant, menuId, job.JobId);
        return await JobAsync(w, menuId, job.JobId);
    }

    private async Task DeliverEventsAsync(PublishWorld w)
    {
        await RelayDynamoUntilSentAsync(Worker, w.Tenant);
        await Worker.DrainAsync(QueueNames.Events);
    }

    private static async Task SoldOutAsync(PublishWorld w, RouteMenu menu, bool soldOut)
    {
        var response = await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/sections/{menu.Section1}/items/{menu.Item1}/sold-out", w.Tenant,
            new { soldOut, draftVersion = await DraftVersionAsync(w, menu.Id) });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Places item 2 hidden in section 2; returns item 2.</summary>
    private static async Task<Guid> HiddenPlacementAsync(PublishWorld w, RouteMenu menu)
    {
        Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{menu.Section2}/items", w.Tenant,
            new { itemId = menu.Item2, draftVersion = await DraftVersionAsync(w, menu.Id) })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await w.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/sections/{menu.Section2}/items/{menu.Item2}", w.Tenant,
            new { hidden = true, draftVersion = await DraftVersionAsync(w, menu.Id) })).StatusCode);
        return menu.Item2;
    }

    private static async Task<bool> FlagAsync(PublishWorld w, Guid menuId) =>
        (await w.Owner.GetJsonAsync<MenuX.Menus.Endpoints.MenuDraftResponse>($"/api/menus/{menuId}", w.Tenant)).HasUnpublishedChanges;

    private static async Task<List<string>> SnapshotKeysAsync(Guid tenant) =>
        [.. ((await localStackS3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, Prefix = SnapshotStorage.TenantPrefix(tenant) }, Ct)).S3Objects ?? [])
            .Select(o => o.Key)];

    private static string Render(Dictionary<string, Dictionary<string, AttributeValue>> items) =>
        string.Join('\n', items.OrderBy(i => i.Key, StringComparer.Ordinal).Select(i => i.Key + ":" + string.Join(';',
            i.Value.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={a.Value.S ?? a.Value.N ?? a.Value.BOOL?.ToString() ?? (a.Value.L is { } l ? string.Join(',', l.Select(x => x.S)) : "?")}"))));
}
