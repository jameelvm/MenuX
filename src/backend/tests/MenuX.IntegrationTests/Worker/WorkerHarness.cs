using Amazon.S3;
using Amazon.SQS;
using Amazon.SQS.Model;
using MenuX.Host.Worker;
using MenuX.Identity.Infrastructure;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Infrastructure.Storage;
using MenuX.Infrastructure.Tenancy;
using MenuX.Tenancy.Deletion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.LocalStack;

[assembly: AssemblyFixture(typeof(MenuX.IntegrationTests.Worker.LocalStackFixture))]

namespace MenuX.IntegrationTests.Worker;

/// <summary>
/// LocalStack with SQS and S3, same image as compose.yaml (4.14.0, no token; versions.md §1.1). Local/CI
/// only, dummy credentials, test data only. The media bucket is created once (versioned, as in AWS).
/// </summary>
public sealed class LocalStackFixture : IAsyncLifetime
{
    public const string BucketPrefix = "menux-it";

    private readonly LocalStackContainer _container = new LocalStackBuilder("localstack/localstack:4.14.0")
        .WithEnvironment("SERVICES", "s3,sqs")
        .WithEnvironment("SQS_ENDPOINT_STRATEGY", "path")
        .WithEnvironment("S3_SKIP_SIGNATURE_VALIDATION", "0") // presigned URLs are checked as in AWS
        .Build();

    public string ServiceUrl => _container.GetConnectionString();

    /// <summary>The running fixture (assembly fixtures start before any test), for the API and worker hosts.</summary>
    public static LocalStackFixture Current { get; private set; } = null!;

    public IAmazonS3 S3 { get; private set; } = null!;

    public static S3Options S3Options => new() { ServiceUrl = Current.ServiceUrl, BucketPrefix = BucketPrefix };

    /// <summary>S3 host settings pointing at this container.</summary>
    public static IDictionary<string, string?> HostSettings => new Dictionary<string, string?>
    {
        ["S3:ServiceUrl"] = Current.ServiceUrl,
        ["S3:BucketPrefix"] = BucketPrefix,
        ["S3:ProvisionBuckets"] = "false",

        // Tests reach the LocalStack container directly, not through the admin dev-server proxy that
        // appsettings.Development.json points at.
        ["Media:UploadBaseUrl"] = string.Empty,
        ["TenantExport:DownloadBaseUrl"] = string.Empty,
        ["Media:PublicBaseUrl"] = $"{Current.ServiceUrl}/{BucketPrefix}-{MenuX.Media.Infrastructure.MediaTable.Bucket}",
    };

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        Current = this;
        S3 = S3ClientFactory.Create(S3Options);
        var registry = new S3BucketRegistry();
        registry.Add(MenuX.Media.Infrastructure.MediaTable.Bucket);
        registry.Add(MenuX.Publishing.Infrastructure.PublishingTable.PublicDataBucket);
        registry.Add(MenuX.Tenancy.Export.TenantExportFiles.Bucket);
        await S3BucketProvisioner.EnsureBucketsAsync(S3, S3Options, registry);
    }

    public async ValueTask DisposeAsync()
    {
        S3?.Dispose();
        await ContainerLogs.SaveAsync(_container, "localstack");
        await _container.DisposeAsync();
    }
}

/// <summary>
/// Worker tests share one PostgreSQL database, and the relay and supervisor work across all tenants, so
/// they run one at a time.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WorkerTestGroup
{
    public const string Name = "Worker";
}

/// <summary>
/// The worker's real composition (<see cref="WorkerComposition"/>) without hosted services, so a test
/// drives the relay, consumers and supervisor step by step. Each harness gets its own queue prefix.
/// </summary>
public sealed class WorkerHarness : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    private readonly string _admin;

    private WorkerHarness(ServiceProvider provider, string adminConnectionString) => (_provider, _admin) = (provider, adminConnectionString);

    public IServiceProvider Services => _provider;

    public IAmazonSQS Sqs => _provider.GetRequiredService<IAmazonSQS>();

    public SqsOptions SqsOptions => _provider.GetRequiredService<IOptions<SqsOptions>>().Value;

    public static async Task<WorkerHarness> CreateAsync(
        PostgresFixture db, LocalStackFixture localStack, Action<IServiceCollection>? configure = null,
        IDictionary<string, string?>? settings = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:App"] = db.App(),
            ["ConnectionStrings:Platform"] = db.PlatformConnectionString,
            ["Sqs:ServiceUrl"] = localStack.ServiceUrl,
            ["Sqs:QueuePrefix"] = $"t{Guid.NewGuid():N}"[..12],
            ["Sqs:WaitTimeSeconds"] = "1",
            ["Sqs:RetryBaseDelaySeconds"] = "0",
            ["Sqs:VisibilityTimeoutSeconds"] = "30",
            ["TenantDeletion:QuietPeriod"] = "00:00:00",
            ["TenantDeletion:FirstCheckDelay"] = "00:00:00",
            ["TenantDeletion:SecondCheckDelay"] = "00:00:00",
        };
        foreach (var (key, value) in Dynamo.DynamoDbFixture.HostSettings.Concat(LocalStackFixture.HostSettings))
        {
            values[key] = value;
        }

        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration); // as the host does; module options bind to it
        services.AddMenuXWorker(configuration, runBackgroundServices: false);
        services.AddSingleton<FakeIdentityProvider>();
        services.AddSingleton<IIdentityProviderAccounts>(sp => sp.GetRequiredService<FakeIdentityProvider>());
        services.AddSingleton<FakeInvitationEmails>();
        services.AddSingleton<MenuX.Notifications.Contracts.IInvitationEmails>(sp => sp.GetRequiredService<FakeInvitationEmails>());
        configure?.Invoke(services);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        // As the host would: build the telemetry providers so spans and metrics are recorded.
        _ = provider.GetService<OpenTelemetry.Trace.TracerProvider>();
        _ = provider.GetService<OpenTelemetry.Metrics.MeterProvider>();
        var harness = new WorkerHarness(provider, db.AdminConnectionString);
        await SqsQueueProvisioner.EnsureQueuesAsync(harness.Sqs, harness.SqsOptions);
        return harness;
    }

    public Task<int> RelayAsync() => _provider.GetRequiredService<OutboxRelay>().RelayOnceAsync();

    /// <summary>
    /// Relays the PostgreSQL outbox until <paramref name="tenantId"/> has no unsent rows; returns the rows sent.
    /// The outbox is shared: rows other tests leave unsent (every new tenant writes one, migration 0005) come
    /// first, and one pass sends at most 100 rows, so a single pass may not reach this test's rows.
    /// </summary>
    public async Task<int> RelayUntilSentAsync(Guid tenantId)
    {
        var sent = 0;
        for (var pass = 0; pass < 50; pass++)
        {
            sent += await RelayAsync();
            if (await Sql.ScalarAsync<long>(_admin,
                """
                SELECT (SELECT count(*) FROM tenancy.outbox WHERE published_at IS NULL AND tenant_id = @t)
                     + (SELECT count(*) FROM identity.outbox WHERE published_at IS NULL AND tenant_id = @t)
                """, ("t", tenantId)) == 0)
            {
                return sent;
            }
        }

        throw new InvalidOperationException($"Outbox rows of tenant {tenantId} still unsent after 50 relay passes.");
    }

    /// <summary>One pass of the DynamoDB outbox relay (OUTBOX items → SQS).</summary>
    public Task<int> RelayDynamoAsync() => _provider.GetRequiredService<DynamoOutboxRelay>().RelayOnceAsync();

    public Task<int> PollAsync(string queue) => _provider.GetRequiredService<SqsMessageProcessor>().PollOnceAsync(queue, waitTimeSeconds: 1);

    /// <summary>
    /// Polls until a receive returns nothing. Uses short polls (no wait): LocalStack answers them from one queue
    /// copy, so an empty answer means empty, and a long poll would add a second of idle waiting to every drain.
    /// The limit only stops an endless loop: other tests may have left hundreds of messages, 10 come with each poll.
    /// </summary>
    public async Task<int> DrainAsync(string queue, int maxPolls = 200)
    {
        var total = 0;
        var processor = _provider.GetRequiredService<SqsMessageProcessor>();
        for (var i = 0; i < maxPolls; i++)
        {
            var received = await processor.PollOnceAsync(queue, waitTimeSeconds: 0);
            if (received == 0)
            {
                return total;
            }

            total += received;
        }

        throw new InvalidOperationException($"Queue {queue} did not drain after {maxPolls} polls.");
    }

    /// <summary>Handles what earlier tests left for this queue, for a test that counts its own messages. Worker tests run one at a time.</summary>
    public async Task ClearLeftoversAsync(string queue)
    {
        while (await RelayAsync() > 0)
        {
        }

        await DrainAsync(queue);
    }

    public Task RunSupervisorAsync() => _provider.GetRequiredService<TenantDeletionSupervisor>().RunOnceAsync();

    /// <summary>One supervisor pass and everything it enqueued for <paramref name="tenantId"/>.</summary>
    public async Task RunErasePassAsync(Guid tenantId)
    {
        await RunSupervisorAsync();
        await RelayUntilSentAsync(tenantId);
        await DrainAsync(QueueNames.Tenancy);
    }

    /// <summary>Runs passes until the business is erased: publishing, the other modules, two checks, the end.</summary>
    public async Task EraseAsync(Guid tenantId)
    {
        for (var pass = 0; pass < 10; pass++)
        {
            await RunErasePassAsync(tenantId);
            if (await Sql.ScalarAsync<string>(_admin, "SELECT status FROM tenancy.tenants WHERE id = @t", ("t", tenantId)) == "deleted")
            {
                return;
            }
        }

        throw new InvalidOperationException($"Tenant {tenantId} was not erased after 10 passes.");
    }

    /// <summary>Writes an outbox message as the application role for <paramref name="tenantId"/>, committed.</summary>
    public async Task<Guid> EnqueueAsync(Guid tenantId, OutboundMessage message)
    {
        await using var scope = _provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenantId, null));
        var id = await scope.ServiceProvider.GetRequiredService<IOutbox>().EnqueueAsync(TenancyOutbox.Schema, message);
        await scope.ServiceProvider.GetRequiredService<MenuX.Infrastructure.Persistence.PostgresUnitOfWork>().CommitAsync();
        return id;
    }

    public async Task<string> QueueUrlAsync(string queue) => (await Sqs.GetQueueUrlAsync(SqsOptions.QueueName(queue))).QueueUrl;

    public async Task<string> DeadLetterUrlAsync(string queue) => (await Sqs.GetQueueUrlAsync(SqsOptions.DeadLetterQueueName(queue))).QueueUrl;

    /// <summary>Approximate visible + in-flight counts.</summary>
    public async Task<(int Visible, int InFlight)> CountAsync(string url)
    {
        var attributes = await Sqs.GetQueueAttributesAsync(url, ["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible"]);
        return (attributes.ApproximateNumberOfMessages, attributes.ApproximateNumberOfMessagesNotVisible);
    }

    /// <summary>
    /// Every visible message. One receive returns at most 10, and the queues are shared by all worker tests, so each
    /// batch is hidden while the next one is read; afterwards all are visible again.
    /// </summary>
    public async Task<List<Message>> PeekAsync(string url, int waitSeconds = 1)
    {
        var all = new List<Message>();
        try
        {
            while (true)
            {
                var response = await Sqs.ReceiveMessageAsync(new ReceiveMessageRequest
                {
                    QueueUrl = url,
                    MaxNumberOfMessages = 10,
                    WaitTimeSeconds = all.Count == 0 ? waitSeconds : 0,
                    VisibilityTimeout = 60,
                    MessageAttributeNames = ["All"],
                    MessageSystemAttributeNames = ["All"],
                });
                if (response.Messages is not { Count: > 0 } batch)
                {
                    return all;
                }

                all.AddRange(batch);
            }
        }
        finally
        {
            foreach (var message in all)
            {
                await Sqs.ChangeMessageVisibilityAsync(url, message.ReceiptHandle, 0);
            }
        }
    }

    /// <summary>
    /// True when a visible message with this ID is in the queue. Queues are shared by all worker tests,
    /// so tests check their own message rather than queue-wide counts.
    /// </summary>
    public async Task<bool> ContainsAsync(string url, Guid messageId) =>
        (await PeekAsync(url)).Any(m => HasMessageId(m, messageId));

    public static bool HasMessageId(Message message, Guid messageId) =>
        message.MessageAttributes.TryGetValue(MessageAttributes.MessageId, out var value) && value.StringValue == messageId.ToString();

    public static bool IsForTenant(Message message, Guid tenantId) =>
        message.MessageAttributes.TryGetValue(MessageAttributes.TenantId, out var value) && value.StringValue == tenantId.ToString();

    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}

/// <summary>Superuser SQL helpers for setting up and checking data across tenants.</summary>
public static class Sql
{
    public static async Task<T> ScalarAsync<T>(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync();
        return (T)Convert.ChangeType(result!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Creates a tenant directly (superuser) with the given status; returns its ID.</summary>
    public static async Task<Guid> CreateTenantAsync(string admin, string status = "active")
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(admin, """
            INSERT INTO tenancy.tenants (id, slug, legal_name, display_name, business_type, country_code, default_currency,
                default_language, supported_languages, status, market_pack, home_region)
            VALUES (@id, @slug, 'Test Ltd', 'Test', 'restaurant', 'US', 'USD', 'en-US', ARRAY['en-US'], @status, 'us-pilot', 'us-east-1')
            """, ("id", id), ("slug", $"t-{id:N}"), ("status", status));
        return id;
    }
}

/// <summary>The mail server for worker tests: remembers what was sent and can fail before or after accepting a message.</summary>
public sealed class FakeInvitationEmails : MenuX.Notifications.Contracts.IInvitationEmails
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<MenuX.Notifications.Contracts.InvitationEmail> _sent = new();

    /// <summary>Nothing is accepted while set.</summary>
    public bool Down { get; set; }

    /// <summary>The next message is accepted, but the answer gets lost.</summary>
    public bool LoseNextAnswer { get; set; }

    public IReadOnlyList<MenuX.Notifications.Contracts.InvitationEmail> To(string address) =>
        [.. _sent.Where(m => m.To.Equals(address, StringComparison.OrdinalIgnoreCase))];

    public Task SendAsync(MenuX.Notifications.Contracts.InvitationEmail email, CancellationToken cancellationToken = default)
    {
        if (Down)
        {
            throw new InvalidOperationException("The mail server is down.");
        }

        _sent.Enqueue(email);
        if (LoseNextAnswer)
        {
            LoseNextAnswer = false;
            throw new InvalidOperationException("The mail server's answer was lost.");
        }

        return Task.CompletedTask;
    }
}

/// <summary>The identity provider for worker tests: remembers deleted accounts and can fail on demand.</summary>
public sealed class FakeIdentityProvider : IIdentityProviderAccounts
{
    public System.Collections.Concurrent.ConcurrentQueue<string> Deleted { get; } = new();

    /// <summary>Thrown instead of deleting, while set.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Runs while an account is being deleted, before the provider confirms.</summary>
    public Func<string, Task>? WhileDeleting { get; set; }

    public async Task DeleteAsync(string issuer, string subject, CancellationToken cancellationToken)
    {
        if (WhileDeleting is not null)
        {
            await WhileDeleting(subject);
        }

        if (Failure is not null)
        {
            throw Failure;
        }

        Deleted.Enqueue(subject);
    }
}
