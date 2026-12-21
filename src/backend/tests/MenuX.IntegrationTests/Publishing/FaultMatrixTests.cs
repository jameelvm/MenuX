using System.Diagnostics;
using System.Net;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.IntegrationTests.Worker;
using MenuX.Menus.Application;
using MenuX.Publishing.Application;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// The fault matrix (slice 6d, D6-18; doc 10 §12.2 group 4 "failure injection at each step", group 5 recovery, group 8
/// manifest builds and takedown). For each scenario a clean run records every external call the business makes (API
/// and worker; DynamoDB, S3, SQS, Tenancy/PostgreSQL) and its end state. Then, for each recorded call, the scenario runs
/// again from a fresh business with that call failing <b>before it takes effect</b>, and, for writes, again with it
/// <b>taking effect and its answer lost</b>. Each run recovers the way production does (the client retries with the same
/// idempotency key, SQS redelivers, the reconciler runs) and must end exactly where the clean run ended:
/// <list type="bullet">
/// <item>guests see the old or the new menu, never a mix: every public file lists exactly what <c>CURRENT</c> says, and
/// every snapshot it points to exists with the recorded checksum (checked at the moment of the fault too);</item>
/// <item>nothing stays locked: no menu lock, every job finished, no manifest left dirty;</item>
/// <item>every change took effect once: the same versions, pointer revisions and job results;</item>
/// <item>the "unpublished changes" flags are right (D5-15, D6-12, D6-13).</item>
/// </list>
/// The list of calls is recorded, not written down, so a call added later is tested automatically; a test fixes the
/// minimum number of cases so an empty generator fails.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class FaultMatrixTests(FaultMatrixHost host, ITestOutputHelper output) : IClassFixture<FaultMatrixHost>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;


    private WorkerHarness Worker => host.Worker;

    public static TheoryData<string> Scenarios => [.. ScenarioNames];

    private static readonly string[] ScenarioNames = ["publish", "unchanged", "rollback", "unpublish", "build", "takedown", "reactivation", "qr-create", "qr-revoke"];

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Every_failure_at_every_step_recovers_to_the_clean_result(string scenario)
    {
        var watch = Stopwatch.StartNew();
        var (reference, calls) = await RecordAsync(scenario);
        Assert.NotEmpty(calls);

        var cases = Steps(calls)
            .SelectMany(step => step.Write ? new[] { (step, FaultKind.Before), (step, FaultKind.LostResponse) } : [(step, FaultKind.Before)])
            .ToList();
        // The fresh businesses are prepared first, without faults; then the faulted runs.
        var prepare = Stopwatch.StartNew();
        var runs = await PrepareAsync(scenario, cases.Count);
        var prepared = prepare.Elapsed;
        var failures = new List<string>();
        foreach (var ((step, kind), run) in cases.Zip(runs))
        {
            try
            {
                var outcome = await RunCaseAsync(run, step, kind);
                if (outcome != reference)
                {
                    failures.Add($"{kind} {step}:\n    expected {reference}\n    actual   {outcome}");
                }
            }
#pragma warning disable CA1031 // every case is reported, not only the first
            catch (Exception e)
#pragma warning restore CA1031
            {
                failures.Add($"{kind} {step}: {e.GetType().Name}: {e.Message}");
            }
        }

        output.WriteLine($"{scenario}: {calls.Count} calls, {Steps(calls).Count} steps, {cases.Count} cases, {watch.Elapsed.TotalSeconds:F1} s (preparing businesses {prepared.TotalSeconds:F1} s)");
        Assert.True(failures.Count == 0, $"{failures.Count} of {cases.Count} cases failed:\n" + string.Join("\n", failures));
    }

    /// <summary>Fixes the size of the matrix: a recording that finds (almost) no calls means the generator broke.</summary>
    [Fact]
    public async Task The_matrix_covers_every_service_and_both_hosts()
    {
        var (_, calls) = await RecordAsync("publish");
        foreach (var (call, index) in calls.Select((c, i) => (c, i)))
        {
            output.WriteLine($"#{index} {call}{(call.Write ? " (write)" : "")}");
        }

        Assert.True(calls.Count >= 25, $"only {calls.Count} calls recorded");
        foreach (var service in new[] { "dynamo", "s3", "sqs", "postgres" })
        {
            Assert.Contains(calls, c => c.Service == service);
        }

        Assert.Contains(calls, c => c.Host == "api");
        Assert.Contains(calls, c => c.Host == "worker");
        Assert.Contains(calls, c => c is { Service: "dynamo", Operation: "TransactWriteItems" } && c.Target.Contains("CURRENT", StringComparison.Ordinal));
        Assert.Contains(calls, c => c is { Service: "s3", Operation: "PutObject" } && c.Target.Contains("manifest", StringComparison.Ordinal));
        Assert.Contains(calls, c => c is { Service: "postgres", Operation: "RunWhileTenantActive" });
        Assert.Contains(calls, c => c is { Service: "sqs", Operation: "DeleteMessage" });
    }

    /// <summary>
    /// The distinct steps of a recording: a step is a call by its host, service, operation and the kind of item it
    /// touches. A step that repeats (the same build for a second location, the relay marking a second message) is one
    /// step, faulted at its first occurrence.
    /// </summary>
    private static List<ExternalCall> Steps(IReadOnlyList<ExternalCall> calls) => [.. calls.Distinct()];

    // ---------------------------------------------------------------- one case

    private async Task<(Outcome Outcome, IReadOnlyList<ExternalCall> Calls)> RecordAsync(string scenario)
    {
        var run = (await PrepareAsync(scenario, 1))[0];
        host.Plan.Record(run.World.Tenant);
        await ActAsync(scenario, run);
        var calls = host.Plan.Calls;
        host.Plan.Stop();
        await RecoverAsync(run);
        return (await OutcomeAsync(run), calls);
    }

    /// <summary>
    /// Prepares <paramref name="count"/> fresh businesses without faults, each settled. One after another: the local
    /// DynamoDB and LocalStack containers are the limit, and parallel preparation measured slower.
    /// </summary>
    private async Task<List<Run>> PrepareAsync(string scenario, int count)
    {
        var runs = new List<Run>(count);
        for (var i = 0; i < count; i++)
        {
            var run = await ArrangeAsync(scenario);
            await RecoverAsync(run); // ends settled, so a recording holds only the scenario's own calls
            runs.Add(run);
        }

        return runs;
    }

    private async Task<Outcome> RunCaseAsync(Run run, ExternalCall step, FaultKind kind)
    {
        var scenario = run.Scenario;
        var probeFailures = new List<string>();
        host.Plan.Arm(run.World.Tenant, step, kind);
        host.Plan.OnFire = async () => probeFailures.AddRange(await GuestViewProblemsAsync(run));
        try
        {
            await ActAsync(scenario, run);
        }
#pragma warning disable CA1031 // a fault in a step the test drives is what production's retry would see; recovery follows
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        finally
        {
            Assert.NotNull(host.Plan.Fired); // the call sequence must match the recording
            host.Plan.Stop();
        }

        await RecoverAsync(run);
        Assert.Empty(probeFailures);
        Assert.Empty(await GuestViewProblemsAsync(run));
        return await OutcomeAsync(run);
    }

    // ---------------------------------------------------------------- scenarios

    private sealed record Run(string Scenario, PublishWorld World, Guid MenuA, Guid MenuB, string? Code = null);

    /// <summary>A fresh business with menu A at both locations and menu B at downtown, in the state the scenario starts from.</summary>
    private async Task<Run> ArrangeAsync(string scenario)
    {
        var w = await WorldAsync(DbOf(host), host.Api);
        var a = await MenuAsync(w, w.Downtown, w.Airport);
        var b = await MenuAsync(w, w.Downtown);
        var run = new Run(scenario, w, a.Id, b.Id);
        if (scenario is "publish" or "qr-create")
        {
            return run;
        }

        if (scenario == "qr-revoke")
        {
            await RequestQrUntilAcceptedAsync(run, null);
            await RecoverAsync(run);
            return run with { Code = (await ItemsAsync(w.Tenant)).Values.Single(i => i["SK"].S == PublishingStore.QrPrefix)["PK"].S[3..] };
        }

        await RequestAsync(w, a.Id);
        await RequestAsync(w, b.Id);
        await RecoverAsync(run);
        if (scenario == "rollback")
        {
            await RenameAsync(run, a.Id, "Second");
            await RequestAsync(w, a.Id);
            await RecoverAsync(run);
        }
        else if (scenario == "reactivation")
        {
            await TestDb.SetTenantStatusAsync(DbOf(host), w.Tenant, TenantStatuses.Suspended);
            await RecoverAsync(run);
            await RenameAsync(run, a.Id, "Changed while suspended"); // a draft edit is allowed; it must stay flagged
        }

        return run;
    }

    private async Task ActAsync(string scenario, Run run)
    {
        var w = run.World;
        switch (scenario)
        {
            case "publish":
            case "unchanged":
                await RequestUntilAcceptedAsync(run, "publish", run.MenuA);
                break;
            case "rollback":
                await RequestUntilAcceptedAsync(run, "rollback", run.MenuA, publishNumber: 1);
                break;
            case "unpublish":
                await RequestUntilAcceptedAsync(run, "unpublish", run.MenuA);
                break;
            case "build":
                await InTenantAsync(w.Tenant, sp => sp.GetRequiredService<PublishingStore>().MarkManifestDirtyAsync(w.Downtown, "fault_matrix", host.Clock.GetUtcNow(), Ct));
                break;
            case "takedown":
                await TestDb.SetTenantStatusAsync(DbOf(host), w.Tenant, TenantStatuses.Suspended);
                break;
            case "reactivation":
                await TestDb.SetTenantStatusAsync(DbOf(host), w.Tenant, TenantStatuses.Active);
                break;
            case "qr-create":
                await RequestQrUntilAcceptedAsync(run, null);
                break;
            case "qr-revoke":
                await RequestQrUntilAcceptedAsync(run, run.Code);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        await SettleOnceAsync(run.World.Tenant);
    }

    /// <summary>What a client does: retries a failed request with the same idempotency key until it is accepted.</summary>
    private static async Task RequestUntilAcceptedAsync(Run run, string operation, Guid menuId, long? publishNumber = null)
    {
        var w = run.World;
        var key = PublishRequestTests.NewKey();
        long? draft = null;
        long? revision = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // The values the screen showed, read once (a failed read is read again, as a reload would).
                draft ??= operation == "publish" ? await DraftVersionAsync(w, menuId) : -1;
                revision ??= operation == "publish" ? -1 : (await PublicationAsync(w, menuId)).PointerRevision;
                using var response = operation == "publish"
                    ? await PublishRequestTests.PublishAsync(w.Owner, w.Tenant, menuId, key, draft)
                    : await SendAsync(w.Owner, w, menuId, operation, key, publishNumber, revision);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                if ((int)response.StatusCode < 500)
                {
                    throw new InvalidOperationException($"{operation} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
                }
            }
#pragma warning disable CA1031 // a failed read (an assertion in the test client) or request is tried again; a 4xx is not
            catch (Exception e) when (attempt < 3 && e is not InvalidOperationException)
#pragma warning restore CA1031
            {
            }

            if (attempt == 3)
            {
                throw new InvalidOperationException($"{operation} still failing after {attempt} attempts");
            }
        }
    }

    /// <summary>Creates a QR code at downtown (<paramref name="code"/> null) or revokes one, as a client retrying with the same key.</summary>
    private static async Task RequestQrUntilAcceptedAsync(Run run, string? code)
    {
        var w = run.World;
        var key = PublishRequestTests.NewKey();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = code is null
                    ? await w.Owner.SendAsync(HttpMethod.Post, $"/api/locations/{w.Downtown}/qr-codes", w.Tenant, new { name = "Table 1" },
                        headers: new Dictionary<string, string> { ["Idempotency-Key"] = key })
                    : await w.Owner.SendAsync(HttpMethod.Post, $"/api/qr-codes/{code}/revoke", w.Tenant);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                if ((int)response.StatusCode < 500)
                {
                    throw new InvalidOperationException($"QR request answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
                }
            }
#pragma warning disable CA1031 // a failed request is tried again; a 4xx is not
            catch (Exception e) when (attempt < 3 && e is not InvalidOperationException)
#pragma warning restore CA1031
            {
            }

            if (attempt == 3)
            {
                throw new InvalidOperationException($"QR request still failing after {attempt} attempts");
            }
        }
    }

    private static async Task RenameAsync(Run run, Guid menuId, string name)
    {
        var response = await run.World.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menuId}", run.World.Tenant,
            new { name = MenuChangeRoutes.Text(name), draftVersion = await DraftVersionAsync(run.World, menuId) });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---------------------------------------------------------------- recovery

    /// <summary>One round of what runs in the background: relays and consumers; a failure is left for the next round.</summary>
    private async Task<bool> SettleOnceAsync(Guid tenant)
    {
        var busy = false;
        for (var round = 0; round < 30; round++)
        {
            var work = 0;
            try
            {
                work += await Worker.RelayAsync();
                work += await Worker.RelayDynamoAsync();
                work += await Worker.DrainAsync(MenuX.Infrastructure.Messaging.QueueNames.Events, 200);
                work += await Worker.DrainAsync(MenuX.Infrastructure.Messaging.QueueNames.Publishing, 200);
            }
#pragma warning disable CA1031 // an injected fault in a relay or consumer call: the next round retries, as production does
            catch (Exception)
#pragma warning restore CA1031
            {
                work++;
            }

            if (work == 0)
            {
                return busy;
            }

            busy = true;
        }

        throw new InvalidOperationException($"Tenant {tenant}: the background work did not settle.");
    }

    /// <summary>Background work until quiet, then the reconciler after its thresholds passed, until nothing is left.</summary>
    private async Task RecoverAsync(Run run)
    {
        var tenant = run.World.Tenant;
        for (var round = 0; round < 8; round++)
        {
            await SettleOnceAsync(tenant);
            if (await QuietAsync(run))
            {
                return;
            }

            host.Clock.Advance(TimeSpan.FromMinutes(20)); // leases expired, the reconciler's thresholds passed
            await Worker.Services.GetRequiredService<PublishingReconciler>().RunOnceAsync(t => t == tenant, Ct);
            await Worker.Services.GetRequiredService<ReactivationReconciler>().RunOnceAsync(t => t == tenant, Ct);
        }

        throw new InvalidOperationException($"Tenant {tenant} did not recover: {await OutcomeAsync(run)}");
    }

    private static async Task<bool> QuietAsync(Run run)
    {
        var items = await ItemsAsync(run.World.Tenant);
        return !items.Values.Any(i => i.TryGetValue("SK", out var sk) && sk.S == "ACTIVEJOB")
            && !items.Values.Any(i => i.TryGetValue("SK", out var sk) && sk.S == "MANIFEST" && i.TryGetValue("dirty", out var d) && d.BOOL == true)
            && !items.Values.Any(i => i.TryGetValue("SK", out var sk) && sk.S.StartsWith("JOB#", StringComparison.Ordinal)
                && i["status"].S is JobStatuses.Requested or JobStatuses.Building or JobStatuses.Committed)
            && !items.Values.Any(i => i.TryGetValue("GSI2PK", out var g) && g.S is "WORK#OUTBOX" or PublishingStore.ProjectionWorkPartition);
    }

    // ---------------------------------------------------------------- the checks

    /// <summary>The end state, without IDs and times: what must equal the clean run's.</summary>
    private sealed record Outcome(string MenuA, string MenuB, string Downtown, string Airport, string Business);

    private static async Task<Outcome> OutcomeAsync(Run run)
    {
        var w = run.World;
        var items = await ItemsAsync(w.Tenant);
        string Menu(Guid id)
        {
            var current = items.GetValueOrDefault($"T#{w.Tenant:D}#M#{id:D}|CURRENT");
            var versions = items.Keys.Count(k => k.StartsWith($"T#{w.Tenant:D}#M#{id:D}|VER#", StringComparison.Ordinal));
            var jobs = items.Where(i => i.Key.StartsWith($"T#{w.Tenant:D}#M#{id:D}|JOB#", StringComparison.Ordinal))
                .Select(i => i.Value["status"].S + (i.Value.TryGetValue("errors", out var e) && e.L is { Count: > 0 } ? "(" + string.Join(",", e.L.Select(x => x.M["code"].S)) + ")" : ""))
                .Order(StringComparer.Ordinal);
            var locked = items.ContainsKey($"T#{w.Tenant:D}#M#{id:D}|ACTIVEJOB");
            return current is null
                ? $"none v{versions} jobs[{string.Join(",", jobs)}] locked={locked}"
                : $"{current["status"].S} n{current["publishNumber"].N} rev{current["pointerRevision"].N} v{versions} jobs[{string.Join(",", jobs)}] locked={locked}";
        }

        async Task<string> Location(Guid location)
        {
            var file = await ManifestLab.FileAsync(w.Tenant, location);
            var manifest = items.GetValueOrDefault($"T#{w.Tenant:D}#L#{location:D}|MANIFEST");
            var menus = file?.Json["menus"]?.AsArray().Select(m => (m!["menuId"]!.GetValue<string>() == run.MenuA.ToString("D") ? "A" : "B") + m["publishNumber"]!.GetValue<long>());
            return $"{file?.Status ?? "no file"} [{string.Join(",", menus ?? [])}] dirty={manifest?.GetValueOrDefault("dirty")?.BOOL}";
        }

        var flagA = await MenuFlagAsync(w.Tenant, run.MenuA);
        var flagB = await MenuFlagAsync(w.Tenant, run.MenuB);
        var reactivation = await MenuItemAsync(w.Tenant, $"T#{w.Tenant:D}", "REACTIVATION");
        return new Outcome(
            Menu(run.MenuA) + $" flag={flagA}", Menu(run.MenuB) + $" flag={flagB}",
            await Location(w.Downtown), await Location(w.Airport),
            $"reactivation={reactivation?.GetValueOrDefault("handledStatusVersion")?.N ?? "-"} {await QrOutcomeAsync(items)}");
    }

    /// <summary>
    /// The QR codes, routes and their public files, without the random code (slice 6e): one code per accepted
    /// request, its revision written to its file, its file's content.
    /// </summary>
    private static async Task<string> QrOutcomeAsync(Dictionary<string, Dictionary<string, AttributeValue>> items)
    {
        var parts = new List<string>();
        foreach (var item in items.Values.Where(i => i["SK"].S is PublishingStore.QrPrefix or PublishingStore.RoutePrefix).OrderBy(i => i["SK"].S, StringComparer.Ordinal))
        {
            var isQr = item["SK"].S == PublishingStore.QrPrefix;
            var file = isQr
                ? PublicRouteStorage.QrKey(item["PK"].S[3..])
                : PublicRouteStorage.RouteKey(item["tenantSlug"].S, item["locationSlug"].S);
            var content = await SnapshotBytesAsync(file) is { } bytes ? System.Text.Encoding.UTF8.GetString(bytes) : "no file";
            if (isQr)
            {
                content = content.Replace(item["PK"].S[3..], "<code>", StringComparison.Ordinal);
            }

            // Each run has its own business: its IDs and slug are not part of the result.
            content = System.Text.RegularExpressions.Regex.Replace(
                content.Replace(item["tenantSlug"].S, "<slug>", StringComparison.Ordinal),
                "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", "*");

            parts.Add($"{item["SK"].S}:{item.GetValueOrDefault("status")?.S} rev{item["revision"].N}/{item.GetValueOrDefault("projectedRevision")?.N ?? "-"} {content}");
        }

        var keys = items.Keys.Count(k => k.Contains("|QRIDEMP#", StringComparison.Ordinal));
        return $"qr[{string.Join("; ", parts)}] keys={keys}";
    }

    /// <summary>
    /// What a guest could see wrong now: a public file that lists a menu <c>CURRENT</c> doesn't have live there (or
    /// with another version), or a snapshot that is missing or has other bytes than its checksum.
    /// </summary>
    private static async Task<List<string>> GuestViewProblemsAsync(Run run)
    {
        var w = run.World;
        var problems = new List<string>();
        var items = await ItemsAsync(w.Tenant);
        foreach (var location in new[] { w.Downtown, w.Airport })
        {
            var file = await ManifestLab.FileAsync(w.Tenant, location);
            if (file is null || file.Status != ManifestDocument.Available)
            {
                continue;
            }

            foreach (var menu in file.Json["menus"]!.AsArray())
            {
                var menuId = menu!["menuId"]!.GetValue<string>();
                var snapshotKey = menu["snapshotKey"]!.GetValue<string>();
                var number = menu["publishNumber"]!.GetValue<long>();
                var version = items.GetValueOrDefault($"T#{w.Tenant:D}#M#{menuId}|VER#{number:D10}")
                    ?? items.Values.FirstOrDefault(i => i.TryGetValue("PK", out var pk) && pk.S == $"T#{w.Tenant:D}#M#{menuId}"
                        && i["SK"].S.StartsWith("VER#", StringComparison.Ordinal) && long.Parse(i["SK"].S[4..], System.Globalization.CultureInfo.InvariantCulture) == number);
                if (version is null || version["snapshotKey"].S != snapshotKey)
                {
                    problems.Add($"{location}: menu {menuId} v{number} is not a committed version");
                    continue;
                }

                var content = await SnapshotBytesAsync(snapshotKey);
                if (content is null || !StoredSnapshot.Matches(content, version["checksum"].S))
                {
                    problems.Add($"{location}: snapshot of menu {menuId} v{number} is {(content is null ? "missing" : "damaged")}");
                }
            }
        }

        return problems;
    }

    // ---------------------------------------------------------------- helpers

    private static PostgresFixture DbOf(FaultMatrixHost host) => host.Db;

    private async Task InTenantAsync(Guid tenant, Func<IServiceProvider, Task> action)
    {
        await using var scope = Worker.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
        await action(scope.ServiceProvider);
    }

    private static async Task<bool?> MenuFlagAsync(Guid tenant, Guid menuId) =>
        (await MenuItemAsync(tenant, $"T#{tenant:D}", $"MENU#{menuId:D}"))?.GetValueOrDefault("hasUnpublishedChanges")?.BOOL;

    private static async Task<Dictionary<string, AttributeValue>?> MenuItemAsync(Guid tenant, string pk, string sk)
    {
        _ = tenant;
        var response = await DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = DynamoDbFixture.Table(MenuX.Menus.Infrastructure.MenusTable.Name),
            Key = new() { ["PK"] = new(pk), ["SK"] = new(sk) },
            ConsistentRead = true,
        }, Ct);
        return response.IsItemSet ? response.Item : null;
    }

    private static async Task<byte[]?> SnapshotBytesAsync(string key)
    {
        try
        {
            using var response = await LocalStackFixture.Current.S3.GetObjectAsync(ManifestLab.Bucket, key, Ct);
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer, Ct);
            return buffer.ToArray();
        }
        catch (Amazon.S3.AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
