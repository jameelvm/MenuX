using System.Collections.Concurrent;
using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Messaging;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing.Application;
using MenuX.Publishing.Infrastructure;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// Protected tests (doc 10 §12.2 item 8): the eight manifest-build concurrency tests of D5-9. Real builders, stepped
/// by hand, against real DynamoDB Local and S3; <c>409</c> is simulated because LocalStack doesn't return it.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class ManifestConcurrencyTests(PostgresFixture db, LocalStackFixture localStack) : IAsyncLifetime
{
    private static readonly TimeSpan LeaseEnds = TimeSpan.FromSeconds(61);

    private readonly ConcurrentBag<Guid> _tenants = [];
    private WorkerHarness _worker = null!;
    private ManifestLab _lab = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _worker = await WorkerHarness.CreateAsync(db, localStack);
        _lab = new ManifestLab(_worker, db);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var tenant in _tenants)
        {
            await _lab.PurgeAsync(tenant);
        }

        await _worker.DisposeAsync();
    }

    private sealed record Place(Guid Tenant, Guid Location, Guid Menu, ManualClock Clock);

    private async Task<Guid> TenantAsync()
    {
        var tenant = await _lab.TenantAsync();
        _tenants.Add(tenant);
        return tenant;
    }

    /// <summary>A location with publish 1 live and marked; with <paramref name="built"/>, that is built and publish 2 is marked.</summary>
    private async Task<Place> PlaceAsync(bool built = false)
    {
        var tenant = await TenantAsync();
        var place = new Place(tenant, await _lab.LocationAsync(tenant), Guid.CreateVersion7(), new ManualClock());
        await PublishAsync(place, 1);
        if (built)
        {
            Assert.Null(await Builder(place).FinishAsync());
            await PublishAsync(place, 2);
        }

        return place;
    }

    private async Task PublishAsync(Place p, long number)
    {
        await _lab.SetLiveAsync(p.Tenant, p.Location, p.Menu, number);
        await _lab.MarkAsync(p.Tenant, p.Location, p.Clock);
    }

    private StepBuilder Builder(Place p) => _lab.Builder(p.Tenant, p.Location, p.Clock);

    private async Task<ManifestState> StateAsync(Place p) => (await _lab.StateAsync(p.Tenant, p.Location))!;

    private static async Task<ManifestFile> FileAsync(Place p) => (await ManifestLab.FileAsync(p.Tenant, p.Location))!;

    private static async Task<long> ServedAsync(Place p) => (await FileAsync(p)).Menus.Single().PublishNumber;

    private static async Task<int> MessageCountAsync(Place p) => (await ManifestLab.MessagesAsync(p.Tenant, p.Location)).Count;

    private async Task AssertConvergedAsync(Place p, long number)
    {
        var state = await StateAsync(p);
        var file = await FileAsync(p);
        Assert.False(state.Dirty);
        Assert.Equal(state.DirtyVersion, state.BuiltVersion);
        Assert.Null(state.BuildLeaseOwner);
        Assert.Equal(state.BuiltETag, file.ETag);
        Assert.Equal(state.DirtyVersion, file.Json["generation"]!.GetValue<long>());
        Assert.Equal(number, file.Menus.Single().PublishNumber);
    }

    [Fact]
    public async Task M1_the_owner_sees_a_newer_generation_at_its_clear_and_rebuilds_it_itself()
    {
        var p = await PlaceAsync();
        var owner = Builder(p);
        await owner.ToAsync(ManifestBuildStep.AfterPut);
        await PublishAsync(p, 2);

        Assert.Null(await owner.FinishAsync()); // one message, two generations
        Assert.Equal(2, owner.Puts.Calls);
        await AssertConvergedAsync(p, 2);
    }

    [Fact]
    public async Task M2_no_takeover_while_the_lease_is_valid_and_the_other_message_is_deferred_not_dropped()
    {
        var p = await PlaceAsync();
        var first = Builder(p);
        await first.ToAsync(ManifestBuildStep.AfterClaim);
        var owner = (await StateAsync(p)).BuildLeaseOwner;
        p.Clock.Advance(TimeSpan.FromSeconds(20));

        var deferred = Assert.IsType<MessageDeferredException>(await Builder(p).FinishAsync());
        Assert.InRange(deferred.Delay, TimeSpan.FromSeconds(39), TimeSpan.FromSeconds(41)); // what is left of the lease
        Assert.Equal(owner, (await StateAsync(p)).BuildLeaseOwner);

        Assert.Null(await first.FinishAsync());
        await AssertConvergedAsync(p, 1);
        Assert.Null(await Builder(p).FinishAsync()); // the deferred message comes back: nothing left to do
    }

    [Fact]
    public async Task M3_a_paused_builders_late_write_is_refused_by_S3_and_it_goes_LOST()
    {
        var p = await PlaceAsync(built: true);
        var stale = Builder(p);
        await stale.ToAsync(ManifestBuildStep.BeforePut);
        p.Clock.Advance(LeaseEnds);
        await PublishAsync(p, 3);
        Assert.Null(await Builder(p).FinishAsync());
        var built = await StateAsync(p);
        var file = await FileAsync(p);

        Assert.Null(await stale.FinishAsync());

        Assert.Equal([(int)HttpStatusCode.PreconditionFailed], stale.Puts.Statuses); // it reached S3, and S3 refused it
        Assert.Equal(file.ETag, (await FileAsync(p)).ETag);
        var after = await StateAsync(p);
        Assert.Equal((built.DirtyVersion + 1, true), (after.DirtyVersion, after.Dirty)); // LOST asks for a rebuild …
        Assert.Equal((built.BuiltVersion, built.BuiltETag, null), (after.BuiltVersion, after.BuiltETag, after.BuildLeaseOwner)); // … and nothing else
        Assert.Null(await Builder(p).FinishAsync());
        await AssertConvergedAsync(p, 3);
    }

    [Fact]
    public async Task M4_a_stale_write_that_lands_first_makes_the_owner_re_read_and_overwrite()
    {
        var p = await PlaceAsync(built: true);
        var stale = Builder(p);
        await stale.ToAsync(ManifestBuildStep.BeforePut);
        p.Clock.Advance(LeaseEnds);
        await PublishAsync(p, 3);
        var owner = Builder(p);
        await owner.ToAsync(ManifestBuildStep.BeforePut); // both start from the same ETag

        await stale.ToAsync(ManifestBuildStep.AfterPut);
        Assert.Equal(2, await ServedAsync(p)); // the old content is public for a moment
        Assert.Null(await owner.FinishAsync());

        Assert.Equal([412, 200], owner.Puts.Statuses);
        await AssertConvergedAsync(p, 3);
        var built = await StateAsync(p);
        Assert.Null(await stale.FinishAsync()); // its clear fails: LOST, the built fields stay
        var after = await StateAsync(p);
        Assert.Equal((built.BuiltVersion, built.BuiltETag, true), (after.BuiltVersion, after.BuiltETag, after.Dirty));
        Assert.Equal(3, await ServedAsync(p));
    }

    [Fact]
    public async Task M5_a_crash_right_after_a_stale_write_leaves_the_location_dirty_and_it_is_overwritten()
    {
        var p = await PlaceAsync(built: true);
        var stale = Builder(p);
        await stale.ToAsync(ManifestBuildStep.BeforePut);
        await PublishAsync(p, 3);
        p.Clock.Advance(LeaseEnds);
        await stale.ToAsync(ManifestBuildStep.AfterPut);
        await stale.CrashAsync();

        Assert.Equal(2, await ServedAsync(p)); // stale, but …
        Assert.True((await StateAsync(p)).Dirty); // … still dirty
        Assert.Null(await Builder(p).FinishAsync());
        await AssertConvergedAsync(p, 3);
    }

    [Theory]
    [InlineData("409")]
    [InlineData("404")]
    [InlineData("timeout-not-written")]
    [InlineData("timeout-written")]
    [InlineData("500")]
    public async Task M6_unknown_outcomes_and_conflicts_converge(string fault)
    {
        var p = await PlaceAsync(built: true);
        var builder = Builder(p);
        switch (fault)
        {
            case "409":
                builder.Puts.Refuse = (new AmazonS3Exception("conflict") { StatusCode = HttpStatusCode.Conflict, ErrorCode = "ConditionalRequestConflict" }, 2);
                break;
            case "404": // the object disappears after the HEAD, so If-Match meets no object
                builder.Puts.Before = () => LocalStackFixture.Current.S3.DeleteObjectAsync(
                    new DeleteObjectRequest { BucketName = ManifestLab.Bucket, Key = ManifestStorage.Key(p.Tenant, p.Location) }, Ct);
                break;
            case "timeout-not-written":
                builder.Puts.Refuse = (new OperationCanceledException(), 1);
                break;
            case "timeout-written":
                builder.Puts.LoseResponse = new OperationCanceledException();
                break;
            default:
                builder.Puts.Refuse = (new AmazonS3Exception("internal") { StatusCode = HttpStatusCode.InternalServerError }, 1);
                break;
        }

        Assert.Null(await builder.FinishAsync());
        Assert.True(builder.Puts.Calls >= 2);
        await AssertConvergedAsync(p, 2);
    }

    [Fact]
    public async Task M6_a_write_that_never_succeeds_gives_the_lease_back_and_stays_dirty()
    {
        // Conflicts: a new message. S3 down: this message's own retry, so an outage ends in back-off and the DLQ.
        var p = await PlaceAsync();
        var before = await MessageCountAsync(p);
        var conflicts = Builder(p);
        conflicts.Puts.Refuse = (new AmazonS3Exception("conflict") { StatusCode = HttpStatusCode.Conflict }, 99);
        Assert.Null(await conflicts.FinishAsync());
        Assert.Equal((3, before + 1), (conflicts.Puts.Calls, await MessageCountAsync(p)));

        var down = Builder(p);
        down.Puts.Refuse = (new AmazonS3Exception("down") { StatusCode = HttpStatusCode.ServiceUnavailable }, 99);
        Assert.NotNull(await down.FinishAsync());
        Assert.Equal((3, before + 1), (down.Puts.Calls, await MessageCountAsync(p)));

        var state = await StateAsync(p);
        Assert.True(state.Dirty);
        Assert.Null(state.BuildLeaseOwner);
        Assert.Null(await Builder(p).FinishAsync()); // no waiting for a lease
        await AssertConvergedAsync(p, 1);
    }

    [Fact]
    public async Task M7_duplicate_messages_never_change_the_result()
    {
        var p = await PlaceAsync();
        Assert.Null(await Builder(p).FinishAsync());
        var file = await FileAsync(p);
        for (var i = 0; i < 3; i++)
        {
            var duplicate = Builder(p);
            Assert.Null(await duplicate.FinishAsync());
            Assert.Equal(0, duplicate.Puts.Calls);
        }

        Assert.Equal(file.ETag, (await FileAsync(p)).ETag);
        await AssertConvergedAsync(p, 1);
    }

    /// <summary>
    /// Every ordering of two builders' steps (claim, write, clear), a publish with its mark, the lease expiry that
    /// lets the second builder in, and a crash of the first one at each point. Afterwards only messages nobody
    /// acknowledged are delivered; the file must equal the authoritative state and nothing may be left dirty.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task M8_every_ordering_ends_with_the_authoritative_state(bool manifestExists)
    {
        var schedules = Schedules().ToList();
        Assert.Equal(1218, schedules.Distinct(StringComparer.Ordinal).Count());
        var failures = new ConcurrentBag<string>();
        var takeovers = 0;
        var refused = 0;
        var lanes = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        await Task.WhenAll(Enumerable.Range(0, lanes).Select(async lane =>
        {
            var tenant = await TenantAsync();
            for (var i = lane; i < schedules.Count; i += lanes)
            {
                var (problem, tookOver, refusals) = await RunScheduleAsync(tenant, schedules[i], manifestExists);
                if (problem is not null)
                {
                    failures.Add($"{schedules[i]}: {problem}");
                }

                Interlocked.Add(ref takeovers, tookOver ? 1 : 0);
                Interlocked.Add(ref refused, refusals);
            }
        }));

        Assert.True(failures.IsEmpty, $"{failures.Count} of {schedules.Count} orderings failed:\n" + string.Join('\n', failures.Order().Take(20)));

        // Not vacuous: the second builder really took over, and S3 really refused overtaken writes. (A builder that
        // would create the file late stops at its own deadline check, so there only few writes reach S3.)
        Assert.True(takeovers > 100, $"only {takeovers} takeovers");
        Assert.True(refused > (manifestExists ? 100 : 0), $"only {refused} refused writes");
    }

    /// <summary>
    /// <c>A</c>/<c>B</c> = one step of a builder, <c>M</c> = publish and mark, <c>X</c> = the lease expires, <c>C</c> =
    /// builder A crashes. A always claims first; B starts after X (before it, see M2).
    /// </summary>
    private static IEnumerable<string> Schedules() =>
        new[] { "AAA", "C", "AC", "AAC" }.SelectMany(a => Interleave(a, "XBBBB")).SelectMany(s => Interleave(s, "M")).Select(s => "A" + s);

    private static IEnumerable<string> Interleave(string a, string b) =>
        a.Length == 0 ? [b]
        : b.Length == 0 ? [a]
        : Interleave(a[1..], b).Select(r => a[0] + r).Concat(Interleave(a, b[1..]).Select(r => b[0] + r));

    private async Task<(string? Problem, bool TookOver, int Refused)> RunScheduleAsync(Guid tenant, string schedule, bool manifestExists)
    {
        var p = new Place(tenant, await _lab.LocationAsync(tenant), Guid.CreateVersion7(), new ManualClock());
        long number = 1;
        await PublishAsync(p, number);
        var acknowledged = new HashSet<string>(StringComparer.Ordinal);
        if (manifestExists)
        {
            acknowledged.Add((await ManifestLab.MessagesAsync(p.Tenant, p.Location)).Single());
            Assert.Null(await Builder(p).FinishAsync());
            await PublishAsync(p, ++number);
        }

        var a = Builder(p);
        var b = Builder(p);
        var tookOver = false;
        foreach (var step in schedule)
        {
            switch (step)
            {
                case 'A':
                    await StartAsync(a, acknowledged, p);
                    await a.StepAsync();
                    break;
                case 'B' when b.Run is null:
                    await StartAsync(b, acknowledged, p);
                    var previous = (await StateAsync(p)).BuildLeaseOwner;
                    await b.StepAsync();
                    tookOver = previous is not null && b.At == ManifestBuildStep.AfterClaim;
                    break;
                case 'B':
                    await b.StepAsync();
                    break;
                case 'C':
                    await a.CrashAsync();
                    break;
                case 'M':
                    await PublishAsync(p, ++number);
                    break;
                default:
                    p.Clock.Advance(LeaseEnds);
                    break;
            }
        }

        // Whoever is still running finishes; then the queue delivers what nobody acknowledged.
        foreach (var builder in new[] { a, b })
        {
            if (!builder.Ended)
            {
                await builder.FinishAsync();
            }

            if (builder.Acknowledged)
            {
                acknowledged.Add(builder.Message!);
            }
        }

        for (var delivery = 0; delivery < 12; delivery++)
        {
            var pending = (await ManifestLab.MessagesAsync(p.Tenant, p.Location)).Except(acknowledged).ToList();
            if (pending.Count == 0)
            {
                break;
            }

            p.Clock.Advance(LeaseEnds);
            if (await Builder(p).FinishAsync() is null)
            {
                acknowledged.Add(pending[0]);
            }
        }

        var state = await StateAsync(p);
        var file = await FileAsync(p);
        var served = file.Menus.Single().PublishNumber;
        var problem = served != number ? $"serves publish {served}, authoritative {number} (dirty: {state.Dirty})"
            : state.Dirty || state.BuiltVersion != state.DirtyVersion ? $"dirty: {state.Dirty}, built {state.BuiltVersion} of {state.DirtyVersion}"
            : state.BuiltETag != file.ETag ? "the file isn't the one the state describes"
            : null;
        return (problem, tookOver, a.Puts.Statuses.Concat(b.Puts.Statuses).Count(s => s >= 400));
    }

    /// <summary>Gives a starting builder a message: one nobody acknowledged yet, or else a redelivery.</summary>
    private static async Task StartAsync(StepBuilder builder, HashSet<string> acknowledged, Place p)
    {
        if (builder.Message is null)
        {
            var messages = await ManifestLab.MessagesAsync(p.Tenant, p.Location);
            builder.Message = messages.FirstOrDefault(m => !acknowledged.Contains(m)) ?? messages[0];
        }
    }
}
