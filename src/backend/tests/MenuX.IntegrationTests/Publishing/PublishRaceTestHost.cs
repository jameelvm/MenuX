using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.S3.Model;
using MenuX.Catalog.Infrastructure;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.IntegrationTests.Worker;
using MenuX.Menus.Application;
using MenuX.Menus.Infrastructure;
using MenuX.Publishing.Application;
using MenuX.Publishing.Contracts;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using static MenuX.IntegrationTests.Publishing.Publish;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>What the worker's DynamoDB client does differently: GSI1 lag, failing reads, a relay that dies.</summary>
public sealed class DynamoScript
{
    /// <summary>Menus whose placements GSI1 doesn't show yet (DynamoDB Local has no index lag of its own; doc 12 R-1).</summary>
    public ConcurrentDictionary<Guid, bool> HiddenFromIndex { get; } = new();

    /// <summary>Header reads of this menu that still fail with a throttling error.</summary>
    public (Guid Menu, int Times)? FailHeaderReads { get; set; }

    /// <summary>The relay dies once at this tenant's Publishing outbox: before sending, or after SQS accepted the messages.</summary>
    public (Guid Tenant, bool AfterSend)? RelayCrash { get; set; }

    public void Reset()
    {
        HiddenFromIndex.Clear();
        (FailHeaderReads, RelayCrash) = (null, null);
    }
}

public class DynamoScriptProxy : DispatchProxy
{
    private IAmazonDynamoDB _inner = null!;
    private DynamoScript _script = null!;

    public static IAmazonDynamoDB Wrap(IAmazonDynamoDB inner, DynamoScript script)
    {
        var proxy = Create<IAmazonDynamoDB, DynamoScriptProxy>();
        ((DynamoScriptProxy)(object)proxy)._inner = inner;
        ((DynamoScriptProxy)(object)proxy)._script = script;
        return proxy;
    }

    /// <summary>Replaces the worker's client with a scripted one.</summary>
    public static void Install(IServiceCollection services, DynamoScript script)
    {
        ArgumentNullException.ThrowIfNull(services);
        var original = services.Single(d => d.ServiceType == typeof(IAmazonDynamoDB));
        services.Remove(original);
        services.AddSingleton(sp => Wrap((IAmazonDynamoDB)(original.ImplementationFactory?.Invoke(sp) ?? original.ImplementationInstance
            ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!)), script));
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        switch (args?.FirstOrDefault())
        {
            case QueryRequest { IndexName: DynamoKeys.Gsi1Index } query when !_script.HiddenFromIndex.IsEmpty:
                return QueryAsync(query, args.OfType<CancellationToken>().FirstOrDefault());
            case GetItemRequest get when _script.FailHeaderReads is { Times: > 0 } fail && get.Key[DynamoKeys.Sk].S == $"MENU#{fail.Menu:D}":
                _script.FailHeaderReads = (fail.Menu, fail.Times - 1);
                return Task.FromException<GetItemResponse>(new ProvisionedThroughputExceededException("throttled"));
            case BatchGetItemRequest batch when _script.RelayCrash is { AfterSend: false } crash
                && batch.RequestItems.Any(t => t.Key == DynamoDbFixture.Table(PublishingTable.Name)
                    && t.Value.Keys.Any(k => k[DynamoKeys.Pk].S == $"T#{crash.Tenant:D}#OUTBOX")):
                _script.RelayCrash = null;
                return Task.FromException<BatchGetItemResponse>(new SimulatedCrashException());
            case UpdateItemRequest update when _script.RelayCrash is { AfterSend: true } crash
                && update.TableName == DynamoDbFixture.Table(PublishingTable.Name) && update.Key[DynamoKeys.Pk].S == $"T#{crash.Tenant:D}#OUTBOX":
                _script.RelayCrash = null;
                return Task.FromException<UpdateItemResponse>(new SimulatedCrashException());
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
    }

    private async Task<QueryResponse> QueryAsync(QueryRequest request, CancellationToken ct)
    {
        var response = await _inner.QueryAsync(request, ct);
        response.Items = [.. (response.Items ?? []).Where(i => !(i.TryGetValue(DynamoKeys.Gsi1Sk, out var sk)
            && sk.S.StartsWith("M#", StringComparison.Ordinal) && _script.HiddenFromIndex.ContainsKey(Guid.Parse(sk.S.Split('#')[1]))))];
        return response;
    }
}

/// <summary>Keeps the delayed messages of chosen tenants for the test to deliver by hand; passes the others on.</summary>
public sealed class DelayedMessages
{
    public ConcurrentDictionary<Guid, ConcurrentQueue<(OutboundMessage Message, TimeSpan Delay)>> Held { get; } = new();

    /// <summary>Sends that still fail (SQS down).</summary>
    public int Failures { get; set; }

    public static void Install(IServiceCollection services, DelayedMessages script)
    {
        ArgumentNullException.ThrowIfNull(services);
        var original = services.Single(d => d.ServiceType == typeof(IDelayedMessageSender));
        services.Remove(original);
        services.AddSingleton<IDelayedMessageSender>(sp => new Sender(
            (IDelayedMessageSender)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), script));
    }

    private sealed class Sender(IDelayedMessageSender inner, DelayedMessages script) : IDelayedMessageSender
    {
        public Task SendAsync(OutboundMessage message, TimeSpan delay, CancellationToken cancellationToken)
        {
            if (script.Failures > 0)
            {
                script.Failures--;
                throw new Amazon.SQS.AmazonSQSException("SQS is down.");
            }

            if (message.TenantId is Guid tenant && script.Held.TryGetValue(tenant, out var held))
            {
                held.Enqueue((message, delay));
                return Task.CompletedTask;
            }

            return inner.SendAsync(message, delay, cancellationToken);
        }
    }
}

/// <summary>Every ordering of chains of steps: each chain keeps its own order.</summary>
public static class Orderings
{
    public static IReadOnlyList<string> Merge(params string[] chains)
    {
        ArgumentNullException.ThrowIfNull(chains);
        return [.. chains.Aggregate<string, IEnumerable<string>>([string.Empty], (all, chain) => all.SelectMany(s => Interleave(s, chain)))];
    }

    private static IEnumerable<string> Interleave(string a, string b) =>
        a.Length == 0 ? [b]
        : b.Length == 0 ? [a]
        : Interleave(a[1..], b).Select(r => a[0] + r).Concat(Interleave(a, b[1..]).Select(r => b[0] + r));
}

/// <summary>What a scenario starts from.</summary>
public enum RaceSetup
{
    /// <summary>A new menu, never published.</summary>
    FirstPublish,

    /// <summary>As <see cref="FirstPublish"/>; the catalog change is to a modifier group of the item.</summary>
    ModifierGroup,

    /// <summary>As <see cref="FirstPublish"/>; GSI1 doesn't show the menu's placements when the events are handled.</summary>
    IndexLag,

    /// <summary>Version 1 is live and the draft has the same content; the catalog change is to a hidden item.</summary>
    Unchanged,

    /// <summary>Version 1 is live and the draft was renamed; step X goes back to version 1.</summary>
    Rollback,

    /// <summary>As <see cref="Rollback"/>; step X takes the menu offline.</summary>
    Unpublish,
}

/// <summary>What a run ended with; <see cref="Problem"/> is null when everything held.</summary>
public sealed record RaceResult(string Schedule, string? Problem, bool Stale, bool Flag, string JobStatus);

/// <summary>
/// The real publish job, stopped by hand at its step hooks, with the real catalog API, outbox payloads and Menus
/// event handlers, in any order. Steps of a schedule:
/// <list type="bullet">
/// <item><c>Q</c> request (implied by <c>S</c>) · <c>S</c> capture <c>sourceChangeSeq</c> (the catalog isn't read yet) ·
/// <c>R</c> read the catalog, store the snapshot · <c>P</c> commit (or UNCHANGED) · <c>L</c>/<c>M</c> publication event handled / again</item>
/// <item><c>C</c>/<c>c</c> first / second catalog change committed · <c>E</c>/<c>e</c> its event handled · <c>F</c> the first one again</item>
/// <item><c>K</c> coverage checks of every event handled so far · <c>D</c> draft edit</item>
/// <item><c>X</c> simulated rollback or unpublish commit, with the real event · <c>Y</c> that event handled</item>
/// </list>
/// Two independent verdicts: the safety rule against the real live snapshot file, and the exact flag from a small
/// model of D5-2, D5-15 and D5-20. One lane per tenant; scenarios of a lane run one after another.
/// </summary>
public sealed class RaceLane(PublishingHost host, PublishWorld world, ConcurrentDictionary<Guid, JobRun> runs)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public Guid Tenant => world.Tenant;

    public async Task<RaceResult> RunAsync(string schedule, RaceSetup setup)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var group = setup == RaceSetup.ModifierGroup ? await world.Owner.CreateModifierGroupAsync(Tenant, "Name0") : (Guid?)null;
        var item = await world.Owner.CreateCatalogItemAsync(Tenant, group, group is null ? "Name0" : "Burger");
        var other = setup == RaceSetup.Unchanged ? await world.Owner.CreateCatalogItemAsync(Tenant, name: "Hidden0") : item;
        var menu = await MenuChangeRoutes.BuildAsync(world.Owner, Tenant, item, other, [world.Downtown]);
        var changes = new Changes(group ?? other, group is not null);
        var draftName = "Lunch";
        PublicationPointer? first = null;
        if (setup is RaceSetup.Unchanged or RaceSetup.Rollback or RaceSetup.Unpublish)
        {
            if (setup == RaceSetup.Unchanged)
            {
                await PlaceHiddenAsync(menu);
            }

            first = await PublishQuietlyAsync(menu);
            draftName = "Renamed";
            await RenameAsync(menu, draftName);
            if (setup == RaceSetup.Unchanged)
            {
                draftName = "Lunch"; // edited and edited back: flag set, same content
                await RenameAsync(menu, draftName);
            }
        }

        if (setup == RaceSetup.IndexLag)
        {
            host.Dynamo.HiddenFromIndex[menu.Id] = true;
        }

        // The model of the header (D5-2, D5-15, D5-20).
        var header = await HeaderAsync(menu.Id);
        var (seq, flag, applied) = (Long(header, "changeSeq"), header["hasUnpublishedChanges"].BOOL == true, Long(header, "publicationRevision"));
        var (captured, jobRevision, otherRevision) = (-1L, 0L, 0L);
        var waitingChecks = new List<long>(); // the changeSeq each missed event saw

        JobRun? run = null;
        var problems = new List<string>();
        var held = host.Delayed.Held[Tenant];
        held.Clear();
        foreach (var step in schedule)
        {
            switch (step)
            {
                case 'Q':
                    run = await StartAsync(menu);
                    break;
                case 'S':
                    run ??= await StartAsync(menu);
                    await run.ToAsync(PublishJobStep.AfterSourceRead);
                    captured = run.Ended ? -1 : seq;
                    break;
                case 'R':
                    await run!.ToAsync(PublishJobStep.BeforeCommit);
                    break;
                case 'P':
                    await run!.FinishAsync();
                    jobRevision = (await CurrentAsync(menu))?.PointerRevision ?? 0;
                    break;
                case 'L' or 'M':
                    if (await PublicationEventAsync(run!.JobId) is { } published) // none if the job was SUPERSEDED
                    {
                        await HandleAsync(published.Type, published.Body);
                        if (seq == captured && applied <= jobRevision)
                        {
                            (flag, applied) = (false, jobRevision);
                        }
                    }

                    break;
                case 'C' or 'c':
                    await changes.CommitAsync(world, setup == RaceSetup.Unchanged ? "Hidden" : "Name");
                    break;
                case 'E' or 'e' or 'F':
                    await HandleAsync(changes.EventType, changes.Event(step == 'e' ? 2 : 1));
                    if (setup == RaceSetup.IndexLag)
                    {
                        waitingChecks.Add(seq);
                    }
                    else
                    {
                        (seq, flag) = (seq + 1, true);
                    }

                    break;
                case 'K':
                    await DeliverChecksAsync(held);
                    if (waitingChecks.Contains(seq))
                    {
                        (seq, flag) = (seq + 1, true);
                    }

                    break;
                case 'D':
                    draftName = "Edited";
                    await RenameAsync(menu, draftName);
                    (seq, flag) = (seq + 1, true);
                    break;
                case 'X':
                    otherRevision = await SimulateCommitAsync(menu, first!, setup);
                    break;
                case 'Y':
                    await HandleAsync(PublishingEvents.MenuPublicationCommitted, OtherCommitEvent(menu, setup, otherRevision));
                    if (applied < otherRevision)
                    {
                        (flag, applied) = (true, otherRevision);
                    }

                    break;
                default:
                    throw new InvalidOperationException($"Unknown step {step}.");
            }
        }

        var actual = await FlagAsync(menu.Id);
        var stale = !await IsLiveUpToDateAsync(menu, draftName, changes, setup);
        if (stale && !actual)
        {
            problems.Add("UNSAFE: the live menu is out of date, but the flag says there is nothing to publish");
        }

        if (actual != flag)
        {
            problems.Add($"flag {actual}, expected {flag}");
        }

        // Whatever happened, one undisturbed publish makes it right, and repeated checks leave that alone.
        var status = (await JobAsync(world, menu.Id, run!.JobId)).Status;
        await PublishQuietlyAsync(menu);
        await DeliverChecksAsync(held);
        if (await FlagAsync(menu.Id) || !await IsLiveUpToDateAsync(menu, draftName, changes, setup))
        {
            problems.Add("an undisturbed publish afterwards didn't clear the flag, or isn't up to date");
        }

        host.Dynamo.HiddenFromIndex.TryRemove(menu.Id, out _);
        return new RaceResult(schedule, problems.Count == 0 ? null : string.Join("; ", problems), stale, actual, status);
    }

    // ---------------------------------------------------------------- steps

    public async Task<JobRun> StartAsync(Guid menuId)
    {
        var job = await RequestAsync(world, menuId);
        var run = new JobRun(job.JobId, () => RunJobAsync(host.Worker, Tenant, menuId, job.JobId));
        runs[job.JobId] = run;
        return run;
    }

    private Task<JobRun> StartAsync(RouteMenu menu) => StartAsync(menu.Id);

    /// <summary>Request, run and clear with nothing in between; returns the pointer.</summary>
    internal async Task<PublicationPointer> PublishQuietlyAsync(RouteMenu menu)
    {
        var run = await StartAsync(menu);
        await run.FinishAsync();
        var (type, body) = (await PublicationEventAsync(run.JobId))!.Value;
        await HandleAsync(type, body);
        return (await CurrentAsync(menu))!;
    }

    /// <summary>Runs the Menus handler registered for the message, as the consumer would (Publishing's own are 5d's tests).</summary>
    public async Task HandleAsync(string type, string body)
    {
        var registration = Assert.Single(host.Worker.Services.GetRequiredService<MessageHandlerRegistry>().For(QueueNames.Events, type),
            r => r.HandlerType.Namespace == typeof(CatalogEventsHandler).Namespace);
        await InTenantAsync(async sp =>
        {
            await ((IMessageHandler)sp.GetRequiredService(registration.HandlerType)).HandleAsync(
                new InboundMessage(Guid.NewGuid(), QueueNames.Events, type, Tenant, body, 1), Ct);
            return true;
        });
    }

    private async Task DeliverChecksAsync(ConcurrentQueue<(OutboundMessage Message, TimeSpan Delay)> held)
    {
        foreach (var (message, _) in held)
        {
            await HandleAsync(message.Type, JsonSerializer.Serialize(message.Payload, Json));
        }
    }

    private async Task RenameAsync(RouteMenu menu, string name) =>
        Assert.Equal(HttpStatusCode.OK, (await world.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}", Tenant,
            new { name = MenuChangeRoutes.Text(name), draftVersion = await DraftVersionAsync(world, menu.Id) })).StatusCode);

    private async Task PlaceHiddenAsync(RouteMenu menu)
    {
        Assert.Equal(HttpStatusCode.OK, (await world.Owner.SendAsync(HttpMethod.Post, $"/api/menus/{menu.Id}/sections/{menu.Section2}/items", Tenant,
            new { itemId = menu.Item2, draftVersion = await DraftVersionAsync(world, menu.Id) })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await world.Owner.SendAsync(HttpMethod.Put, $"/api/menus/{menu.Id}/sections/{menu.Section2}/items/{menu.Item2}", Tenant,
            new { hidden = true, draftVersion = await DraftVersionAsync(world, menu.Id) })).StatusCode);
    }

    /// <summary>
    /// Stands in for week 6's ROLLBACK and UNPUBLISH jobs: the pointer moves under the same revision check and takes a
    /// new publish number (doc 04 §4.1), with the event in the same transaction; no <c>VER#</c> item. Must be replaced by the real commits (doc 10 §12.2 item 4).
    /// </summary>
    private async Task<long> SimulateCommitAsync(RouteMenu menu, PublicationPointer first, RaceSetup setup)
    {
        var current = (await CurrentAsync(menu))!;
        var revision = current.PointerRevision + 1;
        return await InTenantAsync(async sp =>
        {
            var writer = sp.GetRequiredService<DynamoItemWriter>();
            var update = new DynamoUpdate().Set("pointerRevision", N(revision)).Set("publishNumber", N(current.PublishNumber + 1));
            _ = setup == RaceSetup.Unpublish
                ? update.Set("status", new(PointerStatuses.Unpublished))
                : update.Set("snapshotKey", new(first.SnapshotKey)).Set("checksum", new(first.Checksum));
            await writer.TransactAsync(
            [
                writer.Update(PublishingTable.Name, new DynamoItemKey(MenuPk(Tenant, menu.Id), "CURRENT"), update,
                    condition: new DynamoCondition("#r = :r", new Dictionary<string, string> { ["#r"] = "pointerRevision" },
                        new Dictionary<string, AttributeValue> { [":r"] = N(current.PointerRevision) })),
                DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(QueueNames.Events, PublishingEvents.MenuPublicationCommitted, Tenant,
                    JsonSerializer.Deserialize<JsonElement>(OtherCommitEvent(menu, setup, revision)))),
            ], cancellationToken: Ct);
            return revision;
        });
    }

    private static string OtherCommitEvent(RouteMenu menu, RaceSetup setup, long revision) => JsonSerializer.Serialize(
        new MenuPublicationCommittedEvent(menu.Id, menu.Id, setup == RaceSetup.Unpublish ? PublicationTypes.Unpublish : PublicationTypes.Rollback, 1, revision, null), Json);

    // ---------------------------------------------------------------- what is true

    internal Task<PublicationPointer?> CurrentAsync(RouteMenu menu) =>
        InTenantAsync(sp => sp.GetRequiredService<PublishingStore>().GetCurrentAsync(menu.Id, Ct));

    /// <summary>Compares the live snapshot file with the latest names in the catalog and the draft.</summary>
    private async Task<bool> IsLiveUpToDateAsync(RouteMenu menu, string draftName, Changes changes, RaceSetup setup)
    {
        if (await CurrentAsync(menu) is not { Status: PointerStatuses.Live } live)
        {
            return false;
        }

        var content = await SnapshotAsync(live);
        return content.Contains($"\"{draftName}\"", StringComparison.Ordinal)
            && (setup == RaceSetup.Unchanged || content.Contains($"\"Name{changes.Count}\"", StringComparison.Ordinal));
    }

    internal static async Task<string> SnapshotAsync(PublicationPointer live)
    {
        using var file = await LocalStackFixture.Current.S3.GetObjectAsync(
            new GetObjectRequest { BucketName = ManifestLab.Bucket, Key = live.SnapshotKey }, Ct);
        using var reader = new StreamReader(file.ResponseStream);
        return await reader.ReadToEndAsync(Ct);
    }

    public async Task<Dictionary<string, AttributeValue>> HeaderAsync(Guid menuId) =>
        (await DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = DynamoDbFixture.Table(MenusTable.Name),
            Key = new() { ["PK"] = new($"T#{Tenant:D}"), ["SK"] = new($"MENU#{menuId:D}") },
            ConsistentRead = true,
        }, Ct)).Item;

    public async Task<bool> FlagAsync(Guid menuId) => (await HeaderAsync(menuId))["hasUnpublishedChanges"].BOOL == true;

    /// <summary>The event the job's commit (or UNCHANGED) wrote to the outbox; null if it wrote none, a failure if more than one.</summary>
    public async Task<(string Type, string Body)?> PublicationEventAsync(Guid jobId)
    {
        var found = new List<Dictionary<string, AttributeValue>>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
            {
                TableName = DynamoDbFixture.Table(PublishingTable.Name),
                KeyConditionExpression = "PK = :pk",
                FilterExpression = "contains(#p, :id) AND #t IN (:c, :u)",
                ExpressionAttributeNames = new() { ["#p"] = "payload", ["#t"] = "type" },
                ExpressionAttributeValues = new()
                {
                    [":pk"] = new($"T#{Tenant:D}#OUTBOX"),
                    [":id"] = new(jobId.ToString("D")),
                    [":c"] = new(PublishingEvents.MenuPublicationCommitted),
                    [":u"] = new(PublishingEvents.MenuPublishUnchanged),
                },
                ConsistentRead = true,
                ExclusiveStartKey = start,
            }, Ct);
            found.AddRange(page.Items ?? []);
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);

        Assert.True(found.Count <= 1, $"{found.Count} publication events for one job");
        return found.Count == 0 ? null : (found[0]["type"].S, found[0]["payload"].S);
    }

    public async Task<T> InTenantAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        await using var scope = host.Worker.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(Tenant, null));
        return await action(scope.ServiceProvider);
    }

    /// <summary>Removes the tenant's items: the outboxes are shared with the other worker tests.</summary>
    public async Task PurgeAsync()
    {
        foreach (var purge in host.Worker.Services.GetServices<ITenantDataPurge>().Where(p => p.ModuleKey is "catalog" or "menus" or "publishing"))
        {
            while (await purge.PurgeAsync(Tenant, Ct) > 0)
            {
            }
        }
    }

    private static long Long(Dictionary<string, AttributeValue> item, string name) =>
        item.TryGetValue(name, out var value) ? long.Parse(value.N, CultureInfo.InvariantCulture) : 0;

    /// <summary>The catalog changes of one scenario and the events their writes stored.</summary>
    private sealed class Changes(Guid id, bool isGroup)
    {
        private readonly List<string> _events = [];

        public int Count => _events.Count;

        public string EventType => isGroup ? MenuX.Catalog.Contracts.CatalogEvents.ModifierGroupChanged : MenuX.Catalog.Contracts.CatalogEvents.ItemChanged;

        public string Event(int number) => _events[number - 1];

        public async Task CommitAsync(PublishWorld w, string prefix)
        {
            var version = Count + 1;
            var response = isGroup
                ? await w.Owner.SendAsync(HttpMethod.Put, $"/api/catalog/modifier-groups/{id}", w.Tenant, CatalogBodies.Group($"{prefix}{version}", version))
                : await w.Owner.SendAsync(HttpMethod.Put, $"/api/catalog/items/{id}", w.Tenant, CatalogBodies.Item($"{prefix}{version}", version));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            // The payload the write really stored, not one made up here (the newest item of the outbox: keys are UUIDv7).
            var page = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
            {
                TableName = DynamoDbFixture.Table(CatalogTable.Name),
                KeyConditionExpression = "PK = :pk",
                ExpressionAttributeValues = new() { [":pk"] = new($"T#{w.Tenant:D}#OUTBOX") },
                ScanIndexForward = false,
                Limit = 1,
                ConsistentRead = true,
            }, Ct);
            Assert.Equal(EventType, page.Items[0]["type"].S);
            Assert.Contains(id.ToString("D"), page.Items[0]["payload"].S, StringComparison.Ordinal);
            _events.Add(page.Items[0]["payload"].S);
        }
    }
}

/// <summary>One run of a publish job that stops at every <see cref="PublishJobStep"/> until it is told to go on.</summary>
public sealed class JobRun(Guid jobId, Func<Task> start)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly Lock _gate = new();
    private TaskCompletionSource _resume = New();
    private TaskCompletionSource _stopped = New();
    private bool _free;
    private Task? _run;

    public Guid JobId => jobId;

    public bool Ended => _run is { IsCompleted: true };

    public PublishJobStep? At { get; private set; }

    /// <summary>Runs until it stops at <paramref name="step"/> or ends.</summary>
    public async Task ToAsync(PublishJobStep step)
    {
        while (!Ended && At != step)
        {
            Go();
            Task stopped;
            lock (_gate)
            {
                stopped = _stopped.Task;
            }

            await Task.WhenAny(_run!, stopped).WaitAsync(Patience, TestContext.Current.CancellationToken);
        }

        if (Ended)
        {
            await _run!;
        }
    }

    public async Task FinishAsync()
    {
        lock (_gate)
        {
            _free = true;
        }

        if (!Ended)
        {
            Go();
        }

        await _run!.WaitAsync(Patience, TestContext.Current.CancellationToken);
    }

    public async Task OnStepAsync(PublishJobStep step)
    {
        Task resume;
        lock (_gate)
        {
            if (_free)
            {
                return;
            }

            At = step;
            resume = _resume.Task;
            _stopped.TrySetResult();
        }

        await resume;
    }

    private void Go()
    {
        if (_run is null)
        {
            _run = Task.Run(start);
            return;
        }

        lock (_gate)
        {
            var resume = _resume;
            (_resume, _stopped) = (New(), New());
            resume.TrySetResult();
        }
    }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
