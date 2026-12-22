using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.S3;
using Amazon.SQS;
using Amazon.SQS.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.IntegrationTests.Api;
using MenuX.IntegrationTests.Worker;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.IntegrationTests.Publishing;

/// <summary>How an injected fault behaves (slice 6d, D6-18).</summary>
public enum FaultKind
{
    /// <summary>The call fails before it takes effect (throttling, a lost connection, a 5xx).</summary>
    Before,

    /// <summary>The call takes effect, then the caller gets an error instead of the answer (lost response, unknown result).</summary>
    LostResponse,
}

/// <summary>One external call: the service, the operation and what it touched, with IDs and times blanked out.</summary>
public sealed record ExternalCall(string Host, string Service, string Operation, string Target, bool Write)
{
    public override string ToString() => $"{Host} {Service} {Operation} {Target}";
}

/// <summary>
/// The fault plan of the matrix (slice 6d): counts the external calls one business makes (every DynamoDB, S3, SQS and
/// Tenancy/PostgreSQL call of the API and the worker that mentions it), records them, and fails exactly one of them.
/// Calls of other businesses pass through untouched, so leftovers of earlier cases don't shift the count.
/// </summary>
public sealed class FaultPlan
{
    private readonly Lock _gate = new();
    private readonly List<ExternalCall> _calls = [];
    private ExternalCall? _armed;
    private FaultKind _kind;

    /// <summary>The business whose calls are counted; null = nothing counted.</summary>
    public Guid? Tenant { get; private set; }

    public IReadOnlyList<ExternalCall> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>The call the fault was injected into, once it fired.</summary>
    public ExternalCall? Fired { get; private set; }

    /// <summary>Runs when the fault fires, before it takes effect (a probe of what guests see at that moment).</summary>
    public Func<Task>? OnFire { get; set; }

    /// <summary>SQS receipt handles of received messages, by the business they belong to (deletes carry only the handle).</summary>
    internal ConcurrentDictionary<string, Guid> Receipts { get; } = new(StringComparer.Ordinal);

    public void Record(Guid tenant) => Start(tenant, null, FaultKind.Before);

    /// <summary>Fails the first call of the business that matches <paramref name="step"/> (host, service, operation, target).</summary>
    public void Arm(Guid tenant, ExternalCall step, FaultKind kind) => Start(tenant, step, kind);

    public void Stop()
    {
        lock (_gate)
        {
            (Tenant, _armed, OnFire) = (null, null, null);
        }
    }

    private void Start(Guid tenant, ExternalCall? step, FaultKind kind)
    {
        lock (_gate)
        {
            _calls.Clear();
            (Tenant, _armed, _kind, Fired, OnFire) = (tenant, step, kind, null, null);
        }
    }

    /// <summary>Counts the call if it belongs to the plan's business; returns the fault to inject into it, if any.</summary>
    internal FaultKind? Next(ExternalCall call, IReadOnlyCollection<Guid> tenants)
    {
        lock (_gate)
        {
            if (Tenant is not Guid tenant || !tenants.Contains(tenant))
            {
                return null;
            }

            _calls.Add(call);
            if (Fired is not null || _armed != call)
            {
                return null;
            }

            Fired = call;
            return _kind;
        }
    }
}

/// <summary>Wraps a client interface; counts and faults its async calls through a <see cref="FaultPlan"/>.</summary>
public class FaultProxy : DispatchProxy
{
    private static readonly MethodInfo InterceptMethod = typeof(FaultProxy).GetMethod(nameof(InterceptAsync), BindingFlags.NonPublic | BindingFlags.Instance)!;

    private object _inner = null!;
    private FaultPlan _plan = null!;
    private string _host = null!;
    private string _service = null!;

    public static T Wrap<T>(T inner, FaultPlan plan, string host, string service)
        where T : class
    {
        var proxy = Create<T, FaultProxy>();
        var self = (FaultProxy)(object)proxy;
        (self._inner, self._plan, self._host, self._service) = (inner, plan, host, service);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.ReturnType == typeof(Task<ReceiveMessageResponse>))
        {
            return RememberAsync((Task<ReceiveMessageResponse>)Pass(targetMethod, args)!);
        }

        if (targetMethod.ReturnType.IsGenericType && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>)
            && Calls.Describe(_service, targetMethod, args ?? [], _plan) is { } described)
        {
            var resultType = targetMethod.ReturnType.GetGenericArguments()[0];
            return InterceptMethod.MakeGenericMethod(resultType).Invoke(this, [targetMethod, args, described]);
        }

        return Pass(targetMethod, args);
    }

    private object? Pass(MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(_inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
    }

    private async Task<ReceiveMessageResponse> RememberAsync(Task<ReceiveMessageResponse> receive)
    {
        var response = await receive;
        Calls.RememberReceipts(response, _plan);
        return response;
    }

    private async Task<TResult> InterceptAsync<TResult>(MethodInfo method, object?[]? args, (ExternalCall Call, IReadOnlyCollection<Guid> Tenants) described)
    {
        var call = described.Call with { Host = _host };
        var fault = _plan.Next(call, described.Tenants);
        if (fault is not null && _plan.OnFire is { } probe)
        {
            await probe();
        }

        if (fault == FaultKind.Before)
        {
            throw Calls.Error(_service, call);
        }

        var result = await (Task<TResult>)Pass(method, args)!;
        if (fault == FaultKind.LostResponse)
        {
            throw Calls.Error(_service, call);
        }

        return result;
    }
}

/// <summary>Describes calls: which business they belong to, what they touch, whether they write.</summary>
internal static partial class Calls
{
    private static readonly string[] DynamoWrites = ["PutItem", "UpdateItem", "DeleteItem", "TransactWriteItems", "BatchWriteItem"];
    private static readonly string[] S3Writes = ["PutObject", "CopyObject", "DeleteObject", "DeleteObjects"];
    private static readonly string[] SqsWrites = ["SendMessage", "SendMessageBatch", "DeleteMessage", "DeleteMessageBatch", "ChangeMessageVisibility"];

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}T[0-9:.]+(Z|[+-]\d{2}:\d{2})")]
    private static partial Regex TimePattern();

    [GeneratedRegex("[0-9a-f]{64}")]
    private static partial Regex HashPattern();

    public static (ExternalCall Call, IReadOnlyCollection<Guid> Tenants)? Describe(string service, MethodInfo method, object?[] args, FaultPlan plan)
    {
        var operation = method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name[..^5] : method.Name;
        switch (service)
        {
            case "postgres":
                // ITenancyApi: the first Guid argument is the business.
                var tenantArg = args.OfType<Guid>().Take(1).ToList();
                return tenantArg.Count == 0 ? null
                    : (new ExternalCall("", service, operation, "", operation == nameof(ITenancyApi.RunWhileTenantActiveAsync)), tenantArg);
            case "registry" or "ratelimit":
                // PostgreSQL calls that name no business (slice 6e): the QR code registry and the admin API counters.
                // They belong to the business under test: the matrix runs one business at a time.
                return plan.Tenant is { } current ? (new ExternalCall("", service, operation, "", Write: true), [current]) : null;
            case "sqs" when operation is "GetQueueUrl" or "ReceiveMessage":
                return null; // not one business's call (receipts are remembered from the response)
            case "sqs" when args.FirstOrDefault() is DeleteMessageRequest or ChangeMessageVisibilityRequest || operation is "DeleteMessage" or "ChangeMessageVisibility":
                var handle = args.OfType<string>().Skip(1).FirstOrDefault()
                    ?? (args.FirstOrDefault() as DeleteMessageRequest)?.ReceiptHandle
                    ?? (args.FirstOrDefault() as ChangeMessageVisibilityRequest)?.ReceiptHandle;
                return handle is not null && plan.Receipts.TryGetValue(handle, out var owner)
                    ? (new ExternalCall("", service, operation, Queue(args), true), [owner]) : null;
        }

        var strings = new List<string>();
        foreach (var arg in args)
        {
            Collect(arg, strings, 0);
        }

        var tenants = strings.SelectMany(s => GuidPattern().Matches(s).Select(m => Guid.Parse(m.Value))).ToHashSet();
        if (tenants.Count == 0 && plan.Tenant is { } underTest && strings.Any(IsGlobalRoute))
        {
            // QR and route items and files are keyed by code or slug, not by business (slice 6e); a revoked file names
            // nothing at all. They belong to the business under test.
            tenants.Add(underTest);
        }

        if (tenants.Count == 0)
        {
            return null;
        }

        var (target, write) = service switch
        {
            "dynamo" => (DynamoTarget(args.FirstOrDefault()), DynamoWrites.Contains(operation)),
            "s3" => (Normalize(string.Join(" ", strings.Where(s => s.StartsWith("data/", StringComparison.Ordinal)).Distinct())), S3Writes.Contains(operation)),
            "sqs" => (Queue(args), SqsWrites.Contains(operation)),
            _ => ("", false),
        };
        return (new ExternalCall("", service, operation, target, write), tenants);
    }

    private static bool IsGlobalRoute(string value) =>
        value.StartsWith("QR#", StringComparison.Ordinal) || value.StartsWith("ROUTE#", StringComparison.Ordinal)
        || value.StartsWith("data/qr/", StringComparison.Ordinal) || value.StartsWith("data/routes/", StringComparison.Ordinal);

    public static void RememberReceipts(ReceiveMessageResponse response, FaultPlan plan)
    {
        foreach (var message in response.Messages ?? [])
        {
            var strings = new List<string>();
            Collect(message, strings, 0);
            foreach (var match in strings.SelectMany(s => GuidPattern().Matches(s)))
            {
                plan.Receipts[message.ReceiptHandle] = Guid.Parse(match.Value);
                if (plan.Tenant == Guid.Parse(match.Value))
                {
                    break;
                }
            }
        }
    }

    public static Exception Error(string service, ExternalCall call) => service switch
    {
        "dynamo" => new AmazonDynamoDBException($"Injected fault: {call}") { StatusCode = System.Net.HttpStatusCode.ServiceUnavailable, ErrorCode = "ServiceUnavailable" },
        "s3" => new AmazonS3Exception($"Injected fault: {call}") { StatusCode = System.Net.HttpStatusCode.ServiceUnavailable, ErrorCode = "SlowDown" },
        "sqs" => new AmazonSQSException($"Injected fault: {call}") { StatusCode = System.Net.HttpStatusCode.InternalServerError, ErrorCode = "InternalError" },
        _ => new NpgsqlException($"Injected fault: {call}"),
    };

    private static string Queue(object?[] args)
    {
        var url = args.OfType<string>().FirstOrDefault(a => a.Contains("://", StringComparison.Ordinal))
            ?? args.Select(a => a?.GetType().GetProperty("QueueUrl")?.GetValue(a) as string).FirstOrDefault(u => u is not null) ?? "";
        return url[(url.LastIndexOf('/') + 1)..];
    }

    /// <summary>The table and the kinds of items touched: <c>publishing CURRENT,PUB#,VER#</c>.</summary>
    private static string DynamoTarget(object? request)
    {
        var pairs = new List<(string Name, string Value)>();
        CollectAttributes(request, pairs, 0);
        var table = request?.GetType().GetProperty("TableName")?.GetValue(request) as string
            ?? pairs.Select(p => p.Name).FirstOrDefault(n => n.StartsWith("menux", StringComparison.Ordinal)) ?? "";
        var kinds = pairs.Where(p => p.Name is "SK" or ":sk" or ":prefix" or ":pub" || (p.Name == "PK" && p.Value.StartsWith("WORK#", StringComparison.Ordinal)))
            .Select(p => Kind(p.Value)).Distinct().Order(StringComparer.Ordinal);
        var tables = request is TransactWriteItemsRequest transact
            ? string.Join(",", transact.TransactItems.Select(i => Short(i.Put?.TableName ?? i.Update?.TableName ?? i.Delete?.TableName ?? i.ConditionCheck?.TableName ?? "")).Distinct())
            : Short(table);
        return $"{tables} {string.Join(",", kinds)}".Trim();
    }

    private static string Short(string table) => table[(table.LastIndexOf('-') + 1)..];

    private static string Kind(string value)
    {
        var normalized = Normalize(value);
        var hash = normalized.IndexOf('#', StringComparison.Ordinal);
        return hash < 0 ? normalized : normalized[..(hash + 1)];
    }

    private static string Normalize(string value) =>
        RouteFilePattern().Replace(QrFilePattern().Replace(
            HashPattern().Replace(TimePattern().Replace(GuidPattern().Replace(value, "*"), "~"), "#hash"), "data/qr/*.json"), "data/routes/*/");

    // QR and route files are named by code and business slug, which differ in every run (slice 6e).
    [GeneratedRegex(@"data/qr/[A-Za-z0-9_-]{22}\.json")]
    private static partial Regex QrFilePattern();

    [GeneratedRegex("data/routes/[^/ ]+/")]
    private static partial Regex RouteFilePattern();

    private static void Collect(object? value, List<string> strings, int depth)
    {
        switch (value)
        {
            case null:
                return;
            case string s:
                strings.Add(s);
                return;
            case MemoryStream stream:
                strings.Add(System.Text.Encoding.UTF8.GetString(stream.ToArray()));
                return;
            case AttributeValue attribute:
                if (attribute.S is { } text)
                {
                    strings.Add(text);
                }

                foreach (var child in (IEnumerable?)attribute.M?.Values ?? Array.Empty<object>())
                {
                    Collect(child, strings, depth + 1);
                }

                foreach (var child in (IEnumerable?)attribute.L ?? Array.Empty<object>())
                {
                    Collect(child, strings, depth + 1);
                }

                return;
            case IDictionary dictionary:
                foreach (DictionaryEntry entry in dictionary)
                {
                    Collect(entry.Value, strings, depth + 1);
                }

                return;
            case IEnumerable sequence when value is not Stream:
                foreach (var child in sequence)
                {
                    Collect(child, strings, depth + 1);
                }

                return;
        }

        var type = value.GetType();
        if (depth > 6 || type.IsPrimitive || type.IsEnum || value is Stream || type.Namespace is null
            || !(type.Namespace.StartsWith("Amazon", StringComparison.Ordinal)))
        {
            return;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length == 0 && property.Name is not ("InputStream" or "ResponseStream"))
            {
                Collect(property.GetValue(value), strings, depth + 1);
            }
        }
    }

    private static void CollectAttributes(object? value, List<(string, string)> pairs, int depth)
    {
        switch (value)
        {
            case null:
                return;
            case IDictionary<string, AttributeValue> map:
                foreach (var (name, attribute) in map)
                {
                    if (attribute.S is { } text)
                    {
                        pairs.Add((name, text));
                    }
                }

                return;
            case IEnumerable sequence when value is not string:
                foreach (var child in sequence)
                {
                    CollectAttributes(child, pairs, depth + 1);
                }

                return;
        }

        var type = value.GetType();
        if (depth > 6 || type.IsPrimitive || value is string || type.Namespace?.StartsWith("Amazon", StringComparison.Ordinal) != true)
        {
            return;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length == 0)
            {
                CollectAttributes(property.GetValue(value), pairs, depth + 1);
            }
        }
    }
}

/// <summary>
/// The API and the worker of the fault matrix, with every DynamoDB, S3, SQS and Tenancy client counted and faulted
/// through one <see cref="FaultPlan"/>, a test clock, and one message per receive (a stable call order).
/// </summary>
public sealed class FaultMatrixHost(PostgresFixture db, LocalStackFixture localStack) : IAsyncLifetime
{
    public FaultPlan Plan { get; } = new();

    public PostgresFixture Db => db;

    public TestClock Clock { get; } = new();

    public ApiFactory Api { get; private set; } = null!;

    public WorkerHarness Worker { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Api = new ApiFactory(db, services => Install(services, "api"));
        Worker = await WorkerHarness.CreateAsync(db, localStack, services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            Install(services, "worker");
            services.AddSingleton(sp => new PublishCommitDynamo(FaultProxy.Wrap(
                DynamoClientFactory.Create(sp.GetRequiredService<IOptions<DynamoOptions>>().Value), Plan, "worker", "dynamo")));
        }, new Dictionary<string, string?> { ["Sqs:MaxMessages"] = "1" });
    }

    private void Install(IServiceCollection services, string host)
    {
        Replace<IAmazonDynamoDB>(services, inner => FaultProxy.Wrap(inner, Plan, host, "dynamo"));
        Replace<IAmazonS3>(services, inner => FaultProxy.Wrap(inner, Plan, host, "s3"));
        if (services.Any(d => d.ServiceType == typeof(IAmazonSQS)))
        {
            Replace<IAmazonSQS>(services, inner => FaultProxy.Wrap(inner, Plan, host, "sqs"));
        }

        Replace<ITenancyApi>(services, inner => FaultProxy.Wrap(inner, Plan, host, "postgres"));
        Replace<MenuX.Publishing.Infrastructure.IQrCodeRegistry>(services, inner => FaultProxy.Wrap(inner, Plan, host, "registry"));
        Replace<MenuX.Infrastructure.Web.IRateLimitStore>(services, inner => FaultProxy.Wrap(inner, Plan, host, "ratelimit"));
    }

    private static void Replace<T>(IServiceCollection services, Func<T, T> wrap)
        where T : class
    {
        foreach (var original in services.Where(d => d.ServiceType == typeof(T)).ToList())
        {
            services.Remove(original);
            services.Add(new ServiceDescriptor(typeof(T), sp => wrap((T)(original.ImplementationFactory?.Invoke(sp) ?? original.ImplementationInstance
                ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!))), original.Lifetime));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Worker.DisposeAsync();
        Api.Dispose();
    }
}
