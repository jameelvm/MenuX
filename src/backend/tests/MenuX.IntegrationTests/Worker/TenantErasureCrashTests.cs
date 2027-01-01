using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.SQS;
using MenuX.Catalog.Infrastructure;
using MenuX.Identity.Infrastructure;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Persistence;
using MenuX.IntegrationTests.Dynamo;
using MenuX.Media.Infrastructure;
using MenuX.Menus.Infrastructure;
using MenuX.Publishing.Infrastructure;
using MenuX.Tenancy.Export;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MenuX.IntegrationTests.Worker;

/// <summary>
/// The crash plan (slice 8f): lists every external call of the erasing worker, and lets the worker die right after one
/// chosen change. From then on every call fails, also the one that would store the error, as if the process were gone.
/// Reads need no crash of their own: dying after one leaves the same data as dying after the change before it.
/// </summary>
internal sealed partial class CrashPlan
{
    private readonly Lock _gate = new();
    private readonly List<string> _changes = [];
    private readonly Dictionary<string, int> _seen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _runs = new(StringComparer.Ordinal);
    private bool _active;
    private string? _armed;
    private string _context = "";
    private int _pass;

    public bool Crashed { get; private set; }

    /// <summary>While set, TenantIndex shows nothing yet, as a DynamoDB index can right after a write (doc 12 R-1).</summary>
    public bool IndexLags { get; set; }

    public IReadOnlyList<string> Changes
    {
        get
        {
            lock (_gate)
            {
                return [.. _changes];
            }
        }
    }

    /// <summary>Starts listing; <paramref name="change"/> = the change after which the worker dies (null = never).</summary>
    public void Start(string? change)
    {
        lock (_gate)
        {
            _changes.Clear();
            _seen.Clear();
            _runs.Clear();
            (_active, _armed, _context, _pass, Crashed) = (true, change, "", 0, false);
        }
    }

    /// <summary>A new worker takes over.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _active = false;
        }
    }

    /// <summary>Called before a call; throws if the worker is dead. Returns whether the worker dies after it.</summary>
    public bool Enter(string call, bool change, string? context = null)
    {
        lock (_gate)
        {
            if (!_active)
            {
                return false;
            }

            if (Crashed)
            {
                throw new WorkerDiedException();
            }

            if (!change)
            {
                return false;
            }

            var step = $"{context ?? _context}: {call}";
            var number = _seen[step] = _seen.GetValueOrDefault(step) + 1;
            step = $"{step} #{number}";
            _changes.Add(step);
            return step == _armed;
        }
    }

    public void Die()
    {
        lock (_gate)
        {
            Crashed = true;
        }
    }

    /// <summary>Npgsql calls this just before it sends a command.</summary>
    public bool OnCommand(NpgsqlCommand command)
    {
        var sql = Spaces().Replace(command.CommandText, " ").Trim();
        lock (_gate)
        {
            if (sql.Contains("status = 'pending_deletion' AND deletion_requested_at", StringComparison.Ordinal))
            {
                _context = $"supervisor {++_pass}";
            }
            else if (sql.Contains("attempts = ms.attempts + 1", StringComparison.Ordinal))
            {
                var module = (string)command.Parameters["module"].Value!;
                _runs[module] = _runs.GetValueOrDefault(module) + 1;
                _context = $"{module} {_runs[module]}";
            }
        }

        // The advisory locks and plain queries change nothing; everything else does.
        var change = !sql.StartsWith("SELECT", StringComparison.Ordinal) || sql.Contains("erase_suspension_reasons", StringComparison.Ordinal);
        if (Enter($"postgres {sql[..Math.Min(sql.Length, 70)]}", change))
        {
            Die(); // this command (and its commit, if nothing else comes first) still goes through
        }

        return true;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

internal sealed class WorkerDiedException() : Exception("The worker process is gone.");

/// <summary>Passes a client's calls through the <see cref="CrashPlan"/>.</summary>
public class CrashProxy : DispatchProxy
{
    private static readonly MethodInfo RunMethod = typeof(CrashProxy).GetMethod(nameof(RunAsync), BindingFlags.NonPublic | BindingFlags.Instance)!;

    private object _inner = null!;
    private CrashPlan _plan = null!;
    private string _service = null!;

    internal static T Wrap<T>(T inner, CrashPlan plan, string service)
        where T : class
    {
        var proxy = Create<T, CrashProxy>();
        var self = (CrashProxy)(object)proxy;
        (self._inner, self._plan, self._service) = (inner, plan, service);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (_plan.IndexLags && args is [QueryRequest { IndexName: DynamoKeys.TenantIndex }, ..])
        {
            return Task.FromResult(new QueryResponse { Items = [], Count = 0 });
        }

        if (targetMethod.ReturnType == typeof(Task))
        {
            return RunPlainAsync(targetMethod, args);
        }

        return targetMethod.ReturnType.IsGenericType && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>)
            ? RunMethod.MakeGenericMethod(targetMethod.ReturnType.GetGenericArguments()[0]).Invoke(this, [targetMethod, args])
            : Pass(targetMethod, args);
    }

    private bool Enter(MethodInfo method, object?[]? args)
    {
        var name = method.Name.Replace("Async", string.Empty, StringComparison.Ordinal);
        var change = !name.StartsWith("Get", StringComparison.Ordinal) && !name.StartsWith("List", StringComparison.Ordinal)
            && name is not ("Query" or "ReceiveMessage" or "BatchGetItem" or "HeadObject");
        var bucket = args?.FirstOrDefault()?.GetType().GetProperty("BucketName")?.GetValue(args[0]) as string;

        // Which module's message comes next isn't fixed, so queue calls are only numbered.
        return _plan.Enter($"{_service} {name} {bucket}".TrimEnd(), change, _service == "sqs" ? "queue" : null);
    }

    private async Task RunPlainAsync(MethodInfo method, object?[]? args)
    {
        var dies = Enter(method, args);
        await (Task)Pass(method, args)!;
        if (dies)
        {
            _plan.Die();
            throw new WorkerDiedException();
        }
    }

    private async Task<TResult> RunAsync<TResult>(MethodInfo method, object?[]? args)
    {
        var dies = Enter(method, args);
        var result = await (Task<TResult>)Pass(method, args)!;
        if (dies)
        {
            _plan.Die();
            throw new WorkerDiedException();
        }

        return result;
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
}

/// <summary>
/// Slice 8f, protected group 3 (doc 10 §12.2; doc 07 §7.3): the worker dies after every single change it makes while it
/// erases a business: files, items, rows, messages and login accounts, in the erase, both checks and the end. A new
/// worker always finishes: nothing of the business is left, it is recorded once, and another business keeps everything.
/// Also doc 12 §9.5 item 15 for the erase: an index that doesn't show the data yet.
/// </summary>
[Collection(WorkerTestGroup.Name)]
public sealed class TenantErasureCrashTests(PostgresFixture db, LocalStackFixture localStack) : IAsyncLifetime
{
    private static readonly Guid OwnerRole = Guid.Parse("0193a000-0000-7000-8000-000000000001");

    private static readonly string[] Tables =
    [
        "tenancy.locations", "tenancy.tenant_exports", "identity.memberships", "identity.membership_roles",
        "identity.membership_locations", "identity.invitations", "identity.roles", "audit.audit_events",
    ];

    private readonly CrashPlan _plan = new();
    private readonly ActivityListener _listener = new()
    {
        ShouldListenTo = source => source.Name == "Npgsql", // Npgsql asks its command filter only while someone listens
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
    };

    private WorkerHarness _worker = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Admin => db.AdminConnectionString;

    public async ValueTask InitializeAsync()
    {
        ActivitySource.AddActivityListener(_listener);
        _worker = await WorkerHarness.CreateAsync(db, localStack, services =>
        {
            Replace<IAmazonDynamoDB>(services, "dynamo");
            Replace<IAmazonS3>(services, "s3");
            Replace<IAmazonSQS>(services, "sqs");
            services.AddSingleton<IIdentityProviderAccounts>(sp =>
                CrashProxy.Wrap<IIdentityProviderAccounts>(sp.GetRequiredService<FakeIdentityProvider>(), _plan, "login"));
            services.AddSingleton(_ =>
            {
                var builder = new NpgsqlDataSourceBuilder(db.PlatformConnectionString);
                builder.ConfigureTracing(o => o.ConfigureCommandFilter(_plan.OnCommand));
                return new PlatformDataSource(builder.Build());
            });
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _worker.DisposeAsync();
        _listener.Dispose();
    }

    [Fact]
    public async Task A_worker_that_dies_after_any_change_is_replaced_by_one_that_finishes_the_erase()
    {
        // The worker handles every business that is due, and the steps are counted: erases that earlier tests left
        // unfinished wait until tomorrow, and their messages are handled now.
        await Sql.ExecuteAsync(Admin, """
            UPDATE tenancy.tenants SET deletion_requested_at = now() WHERE status = 'pending_deletion';
            UPDATE tenancy.tenant_deletion_module_status SET next_attempt_at = now() + interval '1 day' WHERE status <> 'done';
            """);
        await _worker.RunSupervisorAsync();
        await _worker.ClearLeftoversAsync(QueueNames.Tenancy);
        var shared = await CreateUserAsync();
        var other = await SeedAsync(shared, doomed: false);
        var before = await CountsAsync(other);
        Assert.DoesNotContain(0L, before.Values);

        // Without a crash: the list of changes.
        var clean = await SeedAsync(shared);
        _plan.Start(null);
        await _worker.EraseAsync(clean.Tenant);
        _plan.Stop();
        await AssertErasedAsync(clean, "no crash");
        var changes = _plan.Changes;
        Assert.True(changes.Count >= 170, $"Only {changes.Count} changes were seen."); // 179 when written: a blind plan must not pass
        foreach (var expected in new[] { "publishing 1: s3 DeleteObjects", "publishing 1: dynamo", "media 1: s3 DeleteObjects", "catalog 1: dynamo",
            "menus 1: dynamo", "tenancy 1: s3 DeleteObjects", "tenancy 1: postgres DELETE", "identity 1: login Delete", "identity 3: postgres",
            "audit 1: postgres", "queue: sqs SendMessage", "queue: sqs DeleteMessage", "postgres UPDATE tenancy.tenant_deletion_jobs" })
        {
            Assert.Contains(changes, c => c.Contains(expected, StringComparison.Ordinal));
        }

        var failures = new List<string>();
        var stopwatch = Stopwatch.StartNew();
        foreach (var change in changes)
        {
            try
            {
                await CrashAfterAsync(change, shared);
            }
            catch (Exception e) when (e is Xunit.Sdk.XunitException or InvalidOperationException)
            {
                failures.Add($"{change}: {e.Message}");
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{changes.Count} changes in {stopwatch.Elapsed.TotalSeconds:F0} s\n{string.Join('\n', changes)}");
        Assert.True(failures.Count == 0, string.Join('\n', failures));
        Assert.Equal(before, await CountsAsync(other));
        Assert.Equal("active", await Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenants WHERE id = @t", ("t", other.Tenant)));
        Assert.True(await Sql.ScalarAsync<bool>(Admin, "SELECT EXISTS (SELECT 1 FROM identity.users WHERE id = @u)", ("u", shared)));
        Assert.DoesNotContain(shared.ToString(), _worker.Services.GetRequiredService<FakeIdentityProvider>().Deleted);
    }

    [Theory]
    [InlineData(1)] // the first erase misses the public items
    [InlineData(2)] // so does the first check, and the other modules miss theirs
    public async Task What_a_slow_index_hides_is_found_by_the_checks(int passes)
    {
        var doomed = await SeedAsync(await CreateUserAsync());
        _plan.IndexLags = true;
        for (var pass = 0; pass < passes; pass++)
        {
            await _worker.RunErasePassAsync(doomed.Tenant);
        }

        var left = await CountsAsync(doomed);
        Assert.Equal((2L, 2L), (left[$"table {PublishingTable.Name}"], left[$"files {PublishingTable.PublicDataBucket} qr"]));
        Assert.Equal("deleting", await Sql.ScalarAsync<string>(Admin, "SELECT status FROM tenancy.tenants WHERE id = @t", ("t", doomed.Tenant)));

        _plan.IndexLags = false;
        await _worker.EraseAsync(doomed.Tenant);
        await AssertErasedAsync(doomed, "slow index");
    }

    private async Task CrashAfterAsync(string change, Guid shared)
    {
        var doomed = await SeedAsync(shared);
        _plan.Start(change);
        try
        {
            await _worker.EraseAsync(doomed.Tenant);
        }
#pragma warning disable CA1031 // Whatever a dead worker throws; that it died is checked below.
        catch (Exception) when (_plan.Crashed)
#pragma warning restore CA1031
        {
        }

        _plan.Stop();
        Assert.True(_plan.Crashed, "The worker never made this change.");

        // The dead worker's lease runs out and the supervisor's next look is due. Its messages may still arrive as well.
        await Sql.ExecuteAsync(Admin, """
            UPDATE tenancy.tenant_deletion_module_status ms
            SET next_attempt_at = now(), lease_until = CASE WHEN ms.status = 'running' THEN now() - interval '1 second' END
            FROM tenancy.tenant_deletion_jobs j WHERE j.id = ms.job_id AND j.tenant_id = @t AND ms.status <> 'done'
            """, ("t", doomed.Tenant));
        await _worker.EraseAsync(doomed.Tenant);
        await AssertErasedAsync(doomed, change);
        await _worker.Sqs.PurgeQueueAsync(await _worker.QueueUrlAsync(QueueNames.Tenancy), Ct); // the next case starts clean
    }

    private sealed record Business(Guid Tenant, Guid Owner, string QrFile);

    private async Task AssertErasedAsync(Business business, string change)
    {
        foreach (var (place, count) in await CountsAsync(business))
        {
            Assert.True(count == 0, $"{count} left in {place} ({change}).");
        }

        var record = await Sql.ScalarAsync<string>(Admin, """
            SELECT t.status || ' ' || t.display_name || (SELECT string_agg(j.status, ',') FROM tenancy.tenant_deletion_jobs j WHERE j.tenant_id = t.id)
                || ' ' || (SELECT count(*) FROM audit.audit_events WHERE tenant_id IS NULL AND action = 'tenant.deleted' AND target_id = t.id::text)
                || ' ' || (SELECT count(*) FROM tenancy.retired_slugs WHERE slug_hash = tenancy.slug_hash('t-' || replace(t.id::text, '-', '')))
                || ' ' || (SELECT count(*) FROM identity.users WHERE id = @u)
                || ' ' || (SELECT count(*) FROM identity.account_deletions WHERE tenant_id = @t)
                || ' ' || (SELECT count(*) FROM tenancy.outbox WHERE tenant_id = @t)
            FROM tenancy.tenants t WHERE t.id = @t
            """, ("t", business.Tenant), ("u", business.Owner));
        Assert.Equal("deleted completed 1 1 0 0 0", record);
        Assert.Contains(business.Owner.ToString(), _worker.Services.GetRequiredService<FakeIdentityProvider>().Deleted);
    }

    /// <summary>What a business has in every store, old file versions included.</summary>
    private async Task<SortedDictionary<string, long>> CountsAsync(Business business)
    {
        var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in Tables)
        {
            counts[table] = await Sql.ScalarAsync<long>(Admin, $"SELECT count(*) FROM {table} WHERE tenant_id = @t", ("t", business.Tenant));
        }

        counts["suspension reason"] = await Sql.ScalarAsync<long>(Admin,
            "SELECT count(*) FROM audit.audit_events WHERE tenant_id IS NULL AND target_id = @t AND metadata ? 'reason'", ("t", business.Tenant.ToString()));
        foreach (var table in new[] { CatalogTable.Name, MediaTable.Name, MenusTable.Name, PublishingTable.Name })
        {
            var page = await DynamoDbFixture.Current.Client.QueryAsync(new QueryRequest
            {
                TableName = DynamoDbFixture.Table(table),
                IndexName = DynamoKeys.TenantIndex,
                KeyConditionExpression = "TENANT_PK = :t",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = new(DynamoKeys.TenantPartition(business.Tenant)) },
                Select = Amazon.DynamoDBv2.Select.COUNT,
            }, Ct);
            counts[$"table {table}"] = page.Count ?? 0;
        }

        foreach (var (bucket, prefix) in Files(business))
        {
            var page = await localStack.S3.ListVersionsAsync(new ListVersionsRequest { BucketName = LocalStackFixture.S3Options.BucketName(bucket), Prefix = prefix }, Ct);
            counts[$"files {bucket} {prefix.Split('/')[1]}"] = page.Versions?.Count ?? 0;
        }

        return counts;
    }

    private static (string Bucket, string Prefix)[] Files(Business business) =>
    [
        (MediaTable.Bucket, MediaStore.TenantPrefix(business.Tenant)),
        (PublishingTable.PublicDataBucket, SnapshotStorage.TenantPrefix(business.Tenant)),
        (PublishingTable.PublicDataBucket, business.QrFile),
        (TenantExportFiles.Bucket, TenantExportFiles.TenantPrefix(business.Tenant)),
    ];

    /// <summary>A business (its 30 days are over, if doomed) with something in every store that the erase has to empty.</summary>
    private async Task<Business> SeedAsync(Guid shared, bool doomed = true)
    {
        var tenant = await Sql.CreateTenantAsync(Admin);
        var owner = await CreateUserAsync();
        var code = Convert.ToBase64String(Guid.NewGuid().ToByteArray())[..22].Replace('+', '-').Replace('/', '_');
        var business = new Business(tenant, owner, PublicRouteStorage.QrKey(code));
        await Sql.ExecuteAsync(Admin, """
            INSERT INTO tenancy.locations (tenant_id, id, slug, name, timezone, currency, status) VALUES (@t, @l, 'main', 'Main', 'America/New_York', 'USD', 'active');
            INSERT INTO tenancy.tenant_exports (tenant_id, id, status) VALUES (@t, @l, 'expired');
            INSERT INTO identity.roles (id, tenant_id, key, name) VALUES (@r, @t, 'host', 'Host');
            INSERT INTO identity.role_permissions (role_id, permission_key) VALUES (@r, 'item.sold_out');
            INSERT INTO identity.invitations (tenant_id, id, email, role_id, expires_at, invited_by) VALUES (@t, @l, 'invited@example.test', @r, now(), @o);
            INSERT INTO identity.memberships (tenant_id, id, user_id, status) VALUES (@t, @o, @o, 'active'), (@t, @s, @s, 'active');
            INSERT INTO identity.membership_roles (tenant_id, membership_id, role_id) VALUES (@t, @o, @owner), (@t, @s, @r);
            INSERT INTO identity.membership_locations (tenant_id, membership_id, location_id) VALUES (@t, @s, @l);
            INSERT INTO audit.audit_events (id, tenant_id, actor_type, action) VALUES (gen_random_uuid(), @t, 'system', 'test.seeded');
            INSERT INTO audit.audit_events (id, tenant_id, actor_type, action, target_type, target_id, metadata)
                VALUES (gen_random_uuid(), NULL, 'staff', 'tenant.suspended', 'tenant', @t::text, '{"reason":"test"}');
            """, ("t", tenant), ("l", Guid.CreateVersion7()), ("r", Guid.CreateVersion7()), ("o", owner), ("s", shared), ("owner", OwnerRole));

        await using (var services = DynamoDbFixture.Current.Services())
        {
            var writer = DynamoDbFixture.WriterFor(services, tenant);
            var root = DynamoKeys.TenantPartition(tenant);
            foreach (var (table, key) in new (string, DynamoItemKey)[]
            {
                (CatalogTable.Name, new(root, DynamoKeys.Key("ITEM", Guid.CreateVersion7().ToString("D")))),
                (MediaTable.Name, new(root, DynamoKeys.Key("MEDIA", Guid.CreateVersion7().ToString("D")))),
                (MenusTable.Name, new(root, DynamoKeys.Key("MENU", Guid.CreateVersion7().ToString("D")))),
                (PublishingTable.Name, new($"{root}#{DynamoKeys.Key("M", Guid.CreateVersion7().ToString("D"))}", "CURRENT")),
                (PublishingTable.Name, PublishingStore.QrKey(code)),
            })
            {
                await writer.ExecuteAsync(writer.Create(table, key, new Dictionary<string, AttributeValue> { ["status"] = new("active") }), Ct);
            }
        }

        foreach (var (bucket, prefix) in Files(business))
        {
            for (var version = 0; version < 2; version++) // versioned buckets keep the old one
            {
                await localStack.S3.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = LocalStackFixture.S3Options.BucketName(bucket),
                    Key = prefix.EndsWith('/') ? prefix + "file" : prefix,
                    ContentBody = version.ToString(CultureInfo.InvariantCulture),
                }, Ct);
            }
        }

        if (doomed)
        {
            await Sql.ExecuteAsync(Admin,
                "UPDATE tenancy.tenants SET status = 'pending_deletion', deletion_requested_at = now() - interval '31 days' WHERE id = @t", ("t", tenant));
        }

        return business;
    }

    private async Task<Guid> CreateUserAsync()
    {
        var id = Guid.CreateVersion7();
        await Sql.ExecuteAsync(Admin, """
            INSERT INTO identity.users (id, idp_issuer, idp_subject, email, display_name, status, email_verified_at)
            VALUES (@id, 'https://test.idp', @sub, @email, 'Test user', 'active', now())
            """, ("id", id), ("sub", id.ToString()), ("email", $"{id:N}@example.test"));
        return id;
    }

    private void Replace<T>(IServiceCollection services, string service)
        where T : class
    {
        var original = services.Last(d => d.ServiceType == typeof(T));
        services.Remove(original);
        services.Add(new ServiceDescriptor(typeof(T), sp => CrashProxy.Wrap((T)(original.ImplementationFactory?.Invoke(sp) ?? original.ImplementationInstance
            ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!)), _plan, service), original.Lifetime));
    }
}
