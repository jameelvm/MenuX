using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.DynamoDBv2.Model;
using Amazon.S3;
using Amazon.S3.Model;
using MenuX.Infrastructure.Deletion;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Tenancy;
using MenuX.IntegrationTests.Dynamo;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing;
using MenuX.Publishing.Application;
using MenuX.Publishing.Domain;
using MenuX.Publishing.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>A clock that only moves when told to, one per scenario.</summary>
public sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Faults on the S3 manifest write: an action or exception before it, an exception after it took effect.</summary>
public sealed class PutFaults
{
    /// <summary>Runs once, when the write is already under way (after every check of the builder).</summary>
    public Func<Task>? Before { get; set; }

    /// <summary>Thrown instead of writing, this many times.</summary>
    public (Exception Error, int Times)? Refuse { get; set; }

    /// <summary>Thrown once after the write took effect (lost response).</summary>
    public Exception? LoseResponse { get; set; }

    public int Calls { get; set; }

    /// <summary>The status codes S3 really answered with.</summary>
    public List<int> Statuses { get; } = [];
}

public class S3PutProxy : DispatchProxy
{
    private IAmazonS3 _inner = null!;
    private PutFaults _faults = null!;

    public static IAmazonS3 Wrap(IAmazonS3 inner, PutFaults faults)
    {
        var proxy = Create<IAmazonS3, S3PutProxy>();
        ((S3PutProxy)(object)proxy)._inner = inner;
        ((S3PutProxy)(object)proxy)._faults = faults;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name == nameof(IAmazonS3.PutObjectAsync) && args is [PutObjectRequest request, ..])
        {
            return PutAsync(request, args.OfType<CancellationToken>().FirstOrDefault());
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

    private async Task<PutObjectResponse> PutAsync(PutObjectRequest request, CancellationToken ct)
    {
        _faults.Calls++;
        if (_faults.Before is { } before)
        {
            _faults.Before = null;
            await before();
        }

        if (_faults.Refuse is { Times: > 0 } refuse)
        {
            _faults.Refuse = (refuse.Error, refuse.Times - 1);
            throw refuse.Error;
        }

        PutObjectResponse response;
        try
        {
            response = await _inner.PutObjectAsync(request, ct);
            _faults.Statuses.Add((int)response.HttpStatusCode);
        }
        catch (AmazonS3Exception e)
        {
            _faults.Statuses.Add((int)e.StatusCode);
            throw;
        }

        if (_faults.LoseResponse is { } lost)
        {
            _faults.LoseResponse = null;
            throw lost;
        }

        return response;
    }
}

/// <summary>
/// One real manifest builder, advanced by hand. It stops after its claim, directly before its S3 write (after its
/// last consistent lease check) and after the write; <see cref="StepAsync"/> lets it run to the next stop or its end.
/// </summary>
public sealed class StepBuilder(ManifestLab lab, Guid tenant, Guid location, ManualClock clock) : IManifestBuildObserver
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly Lock _gate = new();
    private TaskCompletionSource _resume = New();
    private TaskCompletionSource _stopped = New();
    private bool _free;
    private bool _crash;

    public PutFaults Puts { get; } = new();

    /// <summary>The outbox message this builder handles (set by whoever models the queue).</summary>
    public string? Message { get; set; }

    public Task? Run { get; private set; }

    public bool Ended => Run is { IsCompleted: true };

    /// <summary>The message was acknowledged: the handler returned normally.</summary>
    public bool Acknowledged => Run is { IsCompletedSuccessfully: true };

    public ManifestBuildStep? At { get; private set; }

    public async Task StepAsync()
    {
        if (Ended)
        {
            return;
        }

        StartOrResume();
        await Task.WhenAny(Run!, StoppedTask()).WaitAsync(Patience, TestContext.Current.CancellationToken);
    }

    /// <summary>Steps until the builder stops at <paramref name="step"/>; ending before it fails the test.</summary>
    public async Task ToAsync(ManifestBuildStep step)
    {
        do
        {
            await StepAsync();
            Assert.False(Ended, $"The builder ended before {step}: {Run?.Exception?.InnerException}");
        }
        while (At != step);
    }

    /// <summary>Runs to the end without stopping; returns the handler's exception, if any.</summary>
    public async Task<Exception?> FinishAsync()
    {
        lock (_gate)
        {
            _free = true;
        }

        if (!Ended)
        {
            StartOrResume();
        }

        await Task.WhenAny(Run!).WaitAsync(Patience, TestContext.Current.CancellationToken);
        return Run!.Exception?.InnerException;
    }

    /// <summary>The worker process dies where it stands.</summary>
    public async Task CrashAsync()
    {
        if (Run is null || Ended)
        {
            return;
        }

        _crash = true;
        Assert.IsType<SimulatedCrashException>(await FinishAsync());
    }

    async Task IManifestBuildObserver.OnStepAsync(ManifestBuildStep buildStep, Guid locationId, CancellationToken cancellationToken)
    {
        if (buildStep == ManifestBuildStep.AfterRead)
        {
            return; // not a stop: the lease check that follows belongs to the same step
        }

        Task resume;
        lock (_gate)
        {
            if (_free)
            {
                return;
            }

            At = buildStep;
            resume = _resume.Task;
            _stopped.TrySetResult();
        }

        await resume;
        if (_crash)
        {
            throw new SimulatedCrashException();
        }
    }

    private void StartOrResume()
    {
        if (Run is null)
        {
            Run = Task.Run(() => lab.HandleAsync(tenant, location, clock, this, Puts));
            return;
        }

        lock (_gate)
        {
            var resume = _resume;
            _resume = New();
            _stopped = New();
            resume.TrySetResult();
        }
    }

    private Task StoppedTask()
    {
        lock (_gate)
        {
            return _stopped.Task;
        }
    }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// Manifest builders against real DynamoDB Local, S3 (LocalStack) and PostgreSQL, with the publication state written
/// directly (through the production writer), so a scenario needs no API calls. Purge every tenant at the end
/// (<see cref="PurgeAsync"/>): the outboxes are shared with the other worker tests.
/// </summary>
public sealed class ManifestLab(WorkerHarness worker, PostgresFixture db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string Bucket => LocalStackFixture.S3Options.BucketName(PublishingTable.PublicDataBucket);

    public async Task<Guid> TenantAsync()
    {
        var tenant = await Sql.CreateTenantAsync(db.AdminConnectionString);
        await Sql.ExecuteAsync(db.AdminConnectionString, "DELETE FROM tenancy.outbox WHERE tenant_id = @t", ("t", tenant));
        return tenant;
    }

    public async Task<Guid> LocationAsync(Guid tenant)
    {
        var id = Guid.CreateVersion7();
        await Sql.ExecuteAsync(db.AdminConnectionString,
            "INSERT INTO tenancy.locations (tenant_id, id, slug, name, timezone, currency, status) VALUES (@t, @l, @s, 'Test', 'America/New_York', 'USD', 'active')",
            ("t", tenant), ("l", id), ("s", $"l-{id:N}"));
        return id;
    }

    /// <summary>Runs <paramref name="action"/> in a worker scope of the tenant.</summary>
    public async Task<T> InTenantAsync<T>(Guid tenant, Func<IServiceProvider, Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        await using var scope = worker.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenant, null));
        return await action(scope.ServiceProvider);
    }

    /// <summary>Handles one <c>ManifestDirty</c> message with the registered handler type, as the SQS consumer would.</summary>
    public Task HandleAsync(Guid tenant, Guid location, TimeProvider clock, IManifestBuildObserver observer, PutFaults puts) =>
        InTenantAsync(tenant, async sp =>
        {
            var registration = worker.Services.GetRequiredService<MessageHandlerRegistry>()
                .For(QueueNames.Publishing, PublishingStore.MessageManifestDirty).Single();
            Assert.Equal(TenantRequirement.AnyStatus, registration.TenantRequirement);
            var storage = new ManifestStorage(
                S3PutProxy.Wrap(sp.GetRequiredService<IAmazonS3>(), puts), sp.GetRequiredService<IOptions<MenuX.Infrastructure.Storage.S3Options>>());
            var handler = (IMessageHandler)ActivatorUtilities.CreateInstance(sp, registration.HandlerType, clock, observer, storage);
            await handler.HandleAsync(new InboundMessage(Guid.NewGuid(), QueueNames.Publishing, PublishingStore.MessageManifestDirty, tenant,
                JsonSerializer.Serialize(new ManifestDirtyMessage(location), Json), 1), Ct);
            return true;
        });

    public StepBuilder Builder(Guid tenant, Guid location, ManualClock clock) => new(this, tenant, location, clock);

    /// <summary>The authoritative state: publish <paramref name="number"/> of the menu is live at the location.</summary>
    public Task SetLiveAsync(Guid tenant, Guid location, Guid menu, long number) => InTenantAsync(tenant, async sp =>
    {
        var writer = sp.GetRequiredService<DynamoItemWriter>();
        var pointer = new DynamoItemKey(Publish.MenuPk(tenant, menu), "CURRENT");
        if (number > 1)
        {
            await writer.ExecuteAsync(writer.Update(PublishingTable.Name, pointer,
                new DynamoUpdate().Set("publishNumber", Publish.N(number)).Set("pointerRevision", Publish.N(number))), Ct);
            return true;
        }

        await writer.TransactAsync(
        [
            writer.Create(PublishingTable.Name, pointer, new Dictionary<string, AttributeValue>
            {
                ["menuId"] = new(menu.ToString("D")),
                ["status"] = new(PointerStatuses.Live),
                ["publishNumber"] = Publish.N(1),
                ["pointerRevision"] = Publish.N(1),
                ["snapshotKey"] = new("data/test.json"),
                ["checksum"] = new("test"),
                ["sourceDraftVersion"] = Publish.N(1),
                ["sourceChangeSeq"] = Publish.N(0),
                ["liveDraftVersion"] = Publish.N(1),
                ["locationIds"] = new AttributeValue { L = [new(location.ToString("D"))] },
                ["publishedAt"] = new("2026-12-18T00:00:00.0000000+00:00"),
                ["publishedBy"] = new(Guid.Empty.ToString("D")),
                ["jobId"] = new(Guid.Empty.ToString("D")),
            }),
            writer.Create(PublishingTable.Name, new DynamoItemKey(Publish.LocationPk(tenant, location), $"PUB#{menu:D}"),
                new Dictionary<string, AttributeValue> { ["menuId"] = new(menu.ToString("D")) }),
        ], cancellationToken: Ct);
        return true;
    });

    public Task MarkAsync(Guid tenant, Guid location, TimeProvider clock) => InTenantAsync(tenant, async sp =>
    {
        ArgumentNullException.ThrowIfNull(clock);
        await sp.GetRequiredService<PublishingStore>().MarkManifestDirtyAsync(location, "test", clock.GetUtcNow(), Ct);
        return true;
    });

    public Task<ManifestState?> StateAsync(Guid tenant, Guid location) =>
        InTenantAsync(tenant, sp => sp.GetRequiredService<PublishingStore>().GetManifestAsync(location, Ct));

    /// <summary>The IDs of every <c>ManifestDirty</c> message ever enqueued for the location.</summary>
    public static async Task<List<string>> MessagesAsync(Guid tenant, Guid location)
    {
        var found = new List<string>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
            {
                TableName = DynamoDbFixture.Table(PublishingTable.Name),
                KeyConditionExpression = "PK = :pk",
                FilterExpression = "#t = :t AND contains(#p, :l)",
                ExpressionAttributeNames = new() { ["#t"] = "type", ["#p"] = "payload" },
                ExpressionAttributeValues = new()
                {
                    [":pk"] = new($"T#{tenant:D}#OUTBOX"),
                    [":t"] = new(PublishingStore.MessageManifestDirty),
                    [":l"] = new(location.ToString("D")),
                },
                ConsistentRead = true,
                ExclusiveStartKey = start,
            }, Ct);
            found.AddRange((page.Items ?? []).Select(i => i["messageId"].S));
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);
        return found;
    }

    /// <summary>The public file, or null if there is none.</summary>
    public static async Task<ManifestFile?> FileAsync(Guid tenant, Guid location)
    {
        try
        {
            using var response = await LocalStackFixture.Current.S3.GetObjectAsync(
                new GetObjectRequest { BucketName = Bucket, Key = ManifestStorage.Key(tenant, location) }, Ct);
            using var reader = new StreamReader(response.ResponseStream);
            return new ManifestFile(JsonNode.Parse(await reader.ReadToEndAsync(Ct))!.AsObject(), response.ETag,
                response.Headers.CacheControl, response.Headers.ContentType, response.Metadata[ManifestStorage.GenerationMetadata]);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Every object version and delete marker under the tenant's public prefix.</summary>
    public static async Task<List<string>> ObjectVersionsAsync(Guid tenant) =>
        [.. ((await LocalStackFixture.Current.S3.ListVersionsAsync(
                new ListVersionsRequest { BucketName = Bucket, Prefix = SnapshotStorage.TenantPrefix(tenant) }, Ct)).Versions ?? [])
            .Select(v => v.Key)];

    /// <summary>The production purge of the Publishing module, to completion.</summary>
    public async Task PurgeAsync(Guid tenant)
    {
        var purge = worker.Services.GetServices<ITenantDataPurge>().Single(p => p.ModuleKey == PublishingModule.PurgeModuleKey);
        while (await purge.PurgeAsync(tenant, Ct) > 0)
        {
        }
    }
}

/// <summary>A public manifest as a guest's browser gets it.</summary>
public sealed record ManifestFile(JsonObject Json, string ETag, string? CacheControl, string? ContentType, string? Generation)
{
    public string Status => Json["status"]!.GetValue<string>();

    public IReadOnlyList<(Guid MenuId, long PublishNumber)> Menus =>
        [.. (Json["menus"]?.AsArray() ?? []).Select(m => (Guid.Parse(m!["menuId"]!.GetValue<string>()), m["publishNumber"]!.GetValue<long>()))];
}
