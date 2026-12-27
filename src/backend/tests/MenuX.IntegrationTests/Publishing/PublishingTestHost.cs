using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Dynamo;
using MenuX.IntegrationTests.Media;
using MenuX.IntegrationTests.Worker;
using MenuX.Media.Endpoints;
using MenuX.Publishing.Application;
using MenuX.Publishing.Endpoints;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>
/// One API host and one worker for a publishing test class, with test hooks on the worker: a clock, a job observer
/// (pause, inspect, simulate a crash), faults on the commit's DynamoDB client and a scriptable Tenancy fence.
/// Call <see cref="Reset"/> at the start of each test.
/// </summary>
public sealed class PublishingHost(PostgresFixture db, LocalStackFixture localStack) : IAsyncLifetime
{
    public ApiFactory Api { get; } = new(db);

    public WorkerHarness Worker { get; private set; } = null!;

    public TestClock Clock { get; } = new();

    public TestJobObserver Observer { get; } = new();

    public CommitFaults Commit { get; } = new();

    public TenancyScript Tenancy { get; } = new();

    public DynamoScript Dynamo { get; } = new();

    public DelayedMessages Delayed { get; } = new();

    public async ValueTask InitializeAsync()
    {
        Worker = await WorkerHarness.CreateAsync(db, localStack, services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IPublishJobObserver>(Observer);
            DynamoScriptProxy.Install(services, Dynamo);
            DelayedMessages.Install(services, Delayed);
            services.AddSingleton(sp => new PublishCommitDynamo(CommitProxy.Wrap(
                DynamoClientFactory.Create(sp.GetRequiredService<IOptions<DynamoOptions>>().Value), Commit)));
            var original = services.Single(d => d.ServiceType == typeof(ITenancyApi));
            services.Remove(original);
            services.Add(new ServiceDescriptor(typeof(ITenancyApi), sp => new ScriptedTenancy(
                (ITenancyApi)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), Tenancy), original.Lifetime));
        });
    }

    public void Reset()
    {
        Clock.Reset();
        Observer.OnStep = null;
        Commit.Reset();
        Tenancy.Reset();
        Dynamo.Reset();
        Delayed.Held.Clear();
        Delayed.Failures = 0;
    }

    public async ValueTask DisposeAsync()
    {
        await Worker.DisposeAsync();
        Api.Dispose();
    }
}

/// <summary>Calls <see cref="OnStep"/> at each job step, if set.</summary>
public sealed class TestJobObserver : IPublishJobObserver
{
    public Func<PublishJobStep, Guid, Task>? OnStep { get; set; }

    public Task OnStepAsync(PublishJobStep publishStep, Guid jobId, CancellationToken cancellationToken) =>
        OnStep?.Invoke(publishStep, jobId) ?? Task.CompletedTask;
}

/// <summary>A simulated worker crash: not a transient fault, so the handler keeps its lease.</summary>
public sealed class SimulatedCrashException : Exception
{
    public SimulatedCrashException()
        : base("Simulated worker crash.")
    {
    }

    public SimulatedCrashException(string message)
        : base(message)
    {
    }

    public SimulatedCrashException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Faults on the commit's <c>TransactWriteItems</c>: an action before it, an exception before or after it applies.</summary>
public sealed class CommitFaults
{
    public Func<Task>? BeforeApply { get; set; }

    public Exception? ThrowBeforeApply { get; set; }

    public Exception? ThrowAfterApply { get; set; }

    public int Calls { get; set; }

    public void Reset() => (BeforeApply, ThrowBeforeApply, ThrowAfterApply, Calls) = (null, null, null, 0);
}

public class CommitProxy : DispatchProxy
{
    private IAmazonDynamoDB _inner = null!;
    private CommitFaults _faults = null!;

    public static IAmazonDynamoDB Wrap(IAmazonDynamoDB inner, CommitFaults faults)
    {
        var proxy = Create<IAmazonDynamoDB, CommitProxy>();
        ((CommitProxy)(object)proxy)._inner = inner;
        ((CommitProxy)(object)proxy)._faults = faults;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name == nameof(IAmazonDynamoDB.TransactWriteItemsAsync) && args is [TransactWriteItemsRequest request, ..])
        {
            return TransactAsync(request, args.OfType<CancellationToken>().FirstOrDefault());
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

    private async Task<TransactWriteItemsResponse> TransactAsync(TransactWriteItemsRequest request, CancellationToken ct)
    {
        _faults.Calls++;
        if (_faults.BeforeApply is { } before)
        {
            _faults.BeforeApply = null;
            await before();
        }

        if (_faults.ThrowBeforeApply is { } early)
        {
            _faults.ThrowBeforeApply = null;
            throw early;
        }

        var response = await _inner.TransactWriteItemsAsync(request, ct);
        if (_faults.ThrowAfterApply is { } late)
        {
            _faults.ThrowAfterApply = null;
            throw late;
        }

        return response;
    }
}

/// <summary>What the scripted Tenancy API does differently from the real one.</summary>
public sealed class TenancyScript
{
    /// <summary>The fence reports Unverified without running the action.</summary>
    public bool FenceUnverified { get; set; }

    /// <summary>The fence runs the action, then reports the lock as lost (<c>CompletedLockLost</c>).</summary>
    public bool FenceLosesLock { get; set; }

    /// <summary>Re-check requests fail this many times (database down), then pass through.</summary>
    public int RecheckFailures { get; set; }

    public int RecheckRequests { get; set; }

    /// <summary>Runs once, after a takedown sweep listed its tenants and before it handles them.</summary>
    public Func<Task>? AfterTakedownListing { get; set; }

    public void Reset() => (FenceUnverified, FenceLosesLock, RecheckFailures, RecheckRequests, AfterTakedownListing) = (false, false, 0, 0, null);
}

internal sealed class ScriptedTenancy(ITenancyApi inner, TenancyScript script) : ITenancyApi
{
    public async Task<TenantFenceResult<T>> RunWhileTenantActiveAsync<T>(
        Guid tenantId, Func<TenantStatusSnapshot, CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
    {
        if (script.FenceUnverified)
        {
            return new(TenantFenceOutcome.Unverified, null, default, "scripted_unverified");
        }

        if (script.FenceLosesLock)
        {
            var status = await inner.GetTenantStatusAsync(tenantId, cancellationToken) ?? throw new InvalidOperationException("No tenant.");
            return new(TenantFenceOutcome.CompletedLockLost, status, await action(status, cancellationToken), "scripted_session_lost");
        }

        return await inner.RunWhileTenantActiveAsync(tenantId, action, cancellationToken);
    }

    public Task<Guid?> RequestTenantStatusRecheckAsync(Guid tenantId, string reason, CancellationToken cancellationToken = default)
    {
        script.RecheckRequests++;
        if (script.RecheckFailures > 0)
        {
            script.RecheckFailures--;
            throw new NpgsqlException("database unavailable");
        }

        return inner.RequestTenantStatusRecheckAsync(tenantId, reason, cancellationToken);
    }

    public Task<string?> GetBusinessNameAsync(Guid tenantId, CancellationToken cancellationToken = default) => inner.GetBusinessNameAsync(tenantId, cancellationToken);

    public Task<TenantState?> GetTenantStateAsync(Guid tenantId, CancellationToken cancellationToken = default) => inner.GetTenantStateAsync(tenantId, cancellationToken);

    public Task<TenantStatusSnapshot?> GetTenantStatusAsync(Guid tenantId, CancellationToken cancellationToken = default) => inner.GetTenantStatusAsync(tenantId, cancellationToken);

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

    public async Task<IReadOnlyList<TenantStatusSnapshot>> ListTenantsForTakedownAsync(DateTimeOffset changedSince, CancellationToken cancellationToken = default)
    {
        var tenants = await inner.ListTenantsForTakedownAsync(changedSince, cancellationToken);
        if (script.AfterTakedownListing is { } hook)
        {
            script.AfterTakedownListing = null;
            await hook();
        }

        return tenants;
    }
}

/// <summary>A tenant with two locations, two catalog items and members (owner, admin, downtown-only admin).</summary>
public sealed record PublishWorld(Guid Tenant, Guid Downtown, Guid Airport, Guid Item1, Guid Item2, ApiClient Owner, ApiClient Admin, ApiClient DowntownAdmin);

/// <summary>Helpers shared by the publishing worker and takedown tests.</summary>
internal static class Publish
{
    /// <summary>
    /// The queues and outboxes are shared by every worker test class, so the first test that drains them also works off
    /// what the classes before it left: more than the default 200 messages. A queue that never empties still fails.
    /// </summary>
    private const int BacklogPolls = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<PublishWorld> WorldAsync(PostgresFixture db, ApiFactory api)
    {
        var owner = await api.SignInAsync("pub-owner");
        var admin = await api.SignInAsync("pub-admin");
        var downtownAdmin = await api.SignInAsync("pub-downtown-admin");
        var tenant = await owner.CreateTenantAsync();
        var downtown = await owner.CreateLocationAsync(tenant, "downtown");
        var airport = await owner.CreateLocationAsync(tenant, "airport");
        await TestDb.AddMemberAsync(db, tenant, admin.UserId, TestDb.AdminRole);
        await TestDb.AddMemberAsync(db, tenant, downtownAdmin.UserId, TestDb.AdminRole, downtown);
        var item1 = await owner.CreateCatalogItemAsync(tenant, name: "Burger");
        var item2 = await owner.CreateCatalogItemAsync(tenant, name: "Fries");
        return new PublishWorld(tenant, downtown, airport, item1, item2, owner, admin, downtownAdmin);
    }

    public static Task<RouteMenu> MenuAsync(PublishWorld w, params Guid[] locations) => MenuChangeRoutes.BuildAsync(w.Owner, w.Tenant, w.Item1, w.Item2, locations);

    /// <summary>Uploads a photo and processes it; returns the ready asset.</summary>
    public static async Task<Guid> UploadPhotoAsync(WorkerHarness worker, PublishWorld w)
    {
        var file = TestImages.Create(900, 600);
        var started = await w.Owner.SendAsync(HttpMethod.Post, "/api/media/uploads", w.Tenant, new { contentType = "image/jpeg", bytes = file.Length });
        var upload = (await started.Content.ReadFromJsonAsync<UploadResponse>(Ct))!;
        using var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        using var http = new HttpClient();
        Assert.True((await http.PutAsync(new Uri(upload.UploadUrl), content, Ct)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await w.Owner.SendAsync(HttpMethod.Post, $"/api/media/{upload.Asset.Id}/complete", w.Tenant)).StatusCode);
        for (var pass = 0; pass < 20; pass++) // other tests' outbox leftovers may come first
        {
            await worker.RelayDynamoAsync();
            await worker.DrainAsync(QueueNames.Media);
            if ((await w.Owner.GetJsonAsync<MediaAssetResponse>($"/api/media/{upload.Asset.Id}", w.Tenant)).Status == MenuX.Media.Domain.MediaStatus.Ready)
            {
                return upload.Asset.Id;
            }
        }

        throw new InvalidOperationException("The photo was not processed after 20 passes.");
    }

    /// <summary>The menu's current draft version.</summary>
    public static async Task<long> DraftVersionAsync(PublishWorld w, Guid menuId) =>
        (await w.Owner.GetJsonAsync<MenuX.Menus.Endpoints.MenuDraftResponse>($"/api/menus/{menuId}", w.Tenant)).DraftVersion;

    /// <summary>Requests a publish of the current draft as <paramref name="member"/> (default owner); returns the job.</summary>
    public static async Task<PublishJobResponse> RequestAsync(PublishWorld w, Guid menuId, ApiClient? member = null, string? key = null)
    {
        var response = await PublishRequestTests.PublishAsync(member ?? w.Owner, w.Tenant, menuId, key ?? PublishRequestTests.NewKey(), await DraftVersionAsync(w, menuId));
        return await PublishRequestTests.JobAsync(response);
    }

    /// <summary>Sends <c>POST /rollback</c> or <c>/unpublish</c>; null values are left out of the request.</summary>
    public static Task<HttpResponseMessage> SendAsync(
        ApiClient member, PublishWorld w, Guid menuId, string operation, string? key, long? publishNumber, long? expectedPointerRevision) =>
        member.SendAsync(HttpMethod.Post, $"/api/menus/{menuId}/{operation}", w.Tenant,
            new Dictionary<string, long?> { ["publishNumber"] = publishNumber, ["expectedPointerRevision"] = expectedPointerRevision }
                .Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value),
            headers: key is null ? null : new Dictionary<string, string> { [PublishingEndpoints.IdempotencyHeader] = key });

    /// <summary>Requests a rollback of what is live now to <paramref name="publishNumber"/>; returns the job.</summary>
    public static async Task<PublishJobResponse> RequestRollbackAsync(PublishWorld w, Guid menuId, long publishNumber, ApiClient? member = null) =>
        await PublishRequestTests.JobAsync(await SendAsync(member ?? w.Owner, w, menuId, "rollback", PublishRequestTests.NewKey(), publishNumber,
            (await PublicationAsync(w, menuId)).PointerRevision));

    /// <summary>Requests an unpublish of what is live now; returns the job.</summary>
    public static async Task<PublishJobResponse> RequestUnpublishAsync(PublishWorld w, Guid menuId, ApiClient? member = null) =>
        await PublishRequestTests.JobAsync(await SendAsync(member ?? w.Owner, w, menuId, "unpublish", PublishRequestTests.NewKey(), null,
            (await PublicationAsync(w, menuId)).PointerRevision));

    public static Task<PublishJobResponse> JobAsync(PublishWorld w, Guid menuId, Guid jobId) =>
        w.Owner.GetJsonAsync<PublishJobResponse>($"/api/menus/{menuId}/publish-jobs/{jobId}", w.Tenant);

    public static Task<PublicationResponse> PublicationAsync(PublishWorld w, Guid menuId) =>
        w.Owner.GetJsonAsync<PublicationResponse>($"/api/menus/{menuId}/publication", w.Tenant);

    /// <summary>Runs the job's message through the registered handler in a worker scope, as the SQS consumer would.</summary>
    public static async Task RunJobAsync(WorkerHarness worker, Guid tenant, Guid menuId, Guid jobId)
    {
        var registration = worker.Services.GetRequiredService<MessageHandlerRegistry>()
            .For(QueueNames.Publishing, PublishingStore.MessagePublishJobRequested).Single();
        Assert.Equal(TenantRequirement.AnyStatus, registration.TenantRequirement);
        var scope = worker.Services.CreateAsyncScope();
        await using (scope)
        {
            scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
            var handler = (IMessageHandler)scope.ServiceProvider.GetRequiredService(registration.HandlerType);
            var body = JsonSerializer.Serialize(new PublishJobRequestedMessage(menuId, jobId), Json);
            await handler.HandleAsync(new InboundMessage(Guid.NewGuid(), QueueNames.Publishing, PublishingStore.MessagePublishJobRequested, tenant, body, 1), Ct);
        }
    }

    /// <summary>Sends the tenant's DynamoDB outbox items (every module table) until none of them is unsent.</summary>
    public static async Task RelayDynamoUntilSentAsync(WorkerHarness worker, Guid tenant)
    {
        for (var pass = 0; pass < 50; pass++)
        {
            if (!await HasUnsentDynamoOutboxAsync(tenant))
            {
                return;
            }

            await worker.RelayDynamoAsync();
        }

        throw new InvalidOperationException("The tenant's DynamoDB outbox items were not all sent after 50 relay passes.");
    }

    /// <summary>
    /// Runs the outbox relays and the <c>events</c> and <c>publishing</c> consumers until a full round finds nothing:
    /// what production does in the background.
    /// </summary>
    public static async Task SettleAsync(WorkerHarness worker, Guid tenant)
    {
        for (var round = 0; round < 15; round++)
        {
            await worker.RelayUntilSentAsync(tenant);
            await RelayDynamoUntilSentAsync(worker, tenant);
            if (await worker.DrainAsync(QueueNames.Events, BacklogPolls) + await worker.DrainAsync(QueueNames.Publishing, BacklogPolls) == 0)
            {
                return;
            }
        }

        throw new InvalidOperationException("The tenant's messages did not settle after 15 rounds.");
    }

    /// <summary>Removes the tenant's items: the outboxes and queues are shared with the other worker tests.</summary>
    public static async Task PurgeAsync(WorkerHarness worker, Guid tenant)
    {
        foreach (var purge in worker.Services.GetServices<ITenantDataPurge>().Where(p => p.ModuleKey is "catalog" or "menus" or "publishing"))
        {
            while (await purge.PurgeAsync(tenant, Ct) > 0)
            {
            }
        }
    }

    private static async Task<bool> HasUnsentDynamoOutboxAsync(Guid tenant)
    {
        foreach (var table in new[] { PublishingTable.Name, MenuX.Catalog.Infrastructure.CatalogTable.Name })
        {
            var page = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
            {
                TableName = DynamoDbFixture.Table(table),
                KeyConditionExpression = "PK = :pk",
                FilterExpression = "attribute_exists(GSI2PK)",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":pk"] = new($"T#{tenant:D}#OUTBOX") },
                ConsistentRead = true,
            }, Ct);
            if (page.Items.Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The tenant's Publishing items keyed "PK|SK".</summary>
    public static async Task<Dictionary<string, Dictionary<string, AttributeValue>>> ItemsAsync(Guid tenant) =>
        (await PublishRequestTests.RawItemsAsync(tenant)).ToDictionary(i => $"{i["PK"].S}|{i["SK"].S}", StringComparer.Ordinal);

    public static string MenuPk(Guid tenant, Guid menuId) => $"T#{tenant:D}#M#{menuId:D}";

    public static string LocationPk(Guid tenant, Guid locationId) => $"T#{tenant:D}#L#{locationId:D}";

    public static async Task<Dictionary<string, AttributeValue>?> ItemAsync(string pk, string sk)
    {
        var response = await DynamoDbFixture.Current.Client.GetItemAsync(new GetItemRequest
        {
            TableName = DynamoDbFixture.Table(PublishingTable.Name),
            Key = new Dictionary<string, AttributeValue> { ["PK"] = new(pk), ["SK"] = new(sk) },
            ConsistentRead = true,
        }, Ct);
        return response.Item is { Count: > 0 } item ? item : null;
    }

    /// <summary>Raw test write (setup only): sets attributes on an existing Publishing item.</summary>
    public static Task SetAsync(string pk, string sk, string attribute, AttributeValue value) =>
        DynamoDbFixture.Current.Client.UpdateItemAsync(new UpdateItemRequest
        {
            TableName = DynamoDbFixture.Table(PublishingTable.Name),
            Key = new Dictionary<string, AttributeValue> { ["PK"] = new(pk), ["SK"] = new(sk) },
            UpdateExpression = "SET #a = :v",
            ExpressionAttributeNames = new Dictionary<string, string> { ["#a"] = attribute },
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":v"] = value },
        }, Ct);

    public static AttributeValue N(long value) => new() { N = value.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    public static void AssertStatus(HttpStatusCode expected, HttpResponseMessage response) => Assert.Equal(expected, response.StatusCode);
}
