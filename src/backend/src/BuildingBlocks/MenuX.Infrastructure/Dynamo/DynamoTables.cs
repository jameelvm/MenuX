using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MenuX.Infrastructure.Dynamo;

/// <summary>
/// DynamoDB settings (section <c>Dynamo</c>). Until the final AWS phase only a local endpoint (DynamoDB
/// Local) is allowed; the client uses explicit dummy credentials and never the default credential chain.
/// </summary>
public sealed class DynamoOptions
{
    public const string Section = "Dynamo";

    /// <summary>Local endpoint, e.g. http://localhost:8000 (DynamoDB Local). Required for now.</summary>
    public string ServiceUrl { get; set; } = string.Empty;

    /// <summary>Signing region for the emulator. Not the ADR-17 region decision.</summary>
    public string Region { get; set; } = "us-east-1";

    public string AccessKey { get; set; } = "test";

    public string SecretKey { get; set; } = "test";

    /// <summary>Per-environment table prefix: <c>{prefix}-{module table}</c>, e.g. <c>menux-local-catalog</c>.</summary>
    public string TablePrefix { get; set; } = "menux-local";

    /// <summary>Create the registered tables on start (emulator only; Terraform owns them in AWS).</summary>
    public bool ProvisionTables { get; set; }

    public string TableName(string table) => $"{TablePrefix}-{table}";
}

/// <summary>
/// A module table (doc 07 §1 principle 1: one table per module). Every table gets the keys-only
/// <c>TenantIndex</c> (ADR-09) and the sparse keys-only <c>WorkIndex</c> (principle 13); <c>GSI1</c> is
/// optional. <see cref="GlobalKeyPrefixes"/> lists tenant-owned items whose partition key doesn't start
/// with <c>T#{tenantId}</c> (e.g. public <c>QR#</c> lookups, doc 07 §4); empty for most tables.
/// <see cref="HasOutbox"/>: the module writes <c>OUTBOX</c> items here; the DynamoDB outbox relay drains it.
/// </summary>
public sealed record DynamoTableDefinition(string Name, bool HasGsi1 = false, IReadOnlyList<string>? GlobalKeyPrefixes = null, bool HasOutbox = false)
{
    public IReadOnlyList<string> GlobalKeyPrefixes { get; init; } = GlobalKeyPrefixes ?? [];
}

/// <summary>The registered module tables (logical names such as <c>catalog</c>).</summary>
public sealed class DynamoTableRegistry
{
    private readonly Dictionary<string, DynamoTableDefinition> _tables = new(StringComparer.Ordinal);

    public IReadOnlyCollection<DynamoTableDefinition> All => _tables.Values;

    public void Add(DynamoTableDefinition table)
    {
        ArgumentNullException.ThrowIfNull(table);
        DynamoKeys.Key(table.Name); // same character rules as key segments
        if (!_tables.TryAdd(table.Name, table))
        {
            throw new InvalidOperationException($"DynamoDB table '{table.Name}' is registered twice.");
        }
    }

    public DynamoTableDefinition Get(string table) =>
        _tables.TryGetValue(table, out var definition)
            ? definition
            : throw new DynamoKeyException($"DynamoDB table '{table}' is not registered.");
}

public static class DynamoClientFactory
{
    public static IAmazonDynamoDB Create(DynamoOptions options) => Create(options, configure: null);

    /// <summary>A client with extra settings, e.g. a bounded timeout and retry count for a call made while a lock is held.</summary>
    public static IAmazonDynamoDB Create(DynamoOptions options, Action<AmazonDynamoDBConfig>? configure)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            // The AWS path (IAM role credentials, no static keys) is added in the final AWS phase (doc 10 §12.7).
            throw new InvalidOperationException(
                "Dynamo:ServiceUrl is not set. Until the final AWS phase only DynamoDB Local is supported.");
        }

        var config = new AmazonDynamoDBConfig { ServiceURL = options.ServiceUrl, AuthenticationRegion = options.Region };
        configure?.Invoke(config);
        return new AmazonDynamoDBClient(new BasicAWSCredentials(options.AccessKey, options.SecretKey), config);
    }
}

/// <summary>Creates the registered tables locally with the shape Terraform will use in AWS (on-demand).</summary>
public static class DynamoTableProvisioner
{
    public static async Task EnsureTablesAsync(
        IAmazonDynamoDB dynamo, DynamoOptions options, DynamoTableRegistry registry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dynamo);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(registry);
        foreach (var table in registry.All)
        {
            try
            {
                await dynamo.CreateTableAsync(Definition(options.TableName(table.Name), table), cancellationToken).ConfigureAwait(false);
            }
            catch (ResourceInUseException)
            {
                // Already exists (idempotent start).
            }
        }
    }

    public static CreateTableRequest Definition(string tableName, DynamoTableDefinition table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var attributes = new List<AttributeDefinition>
        {
            new(DynamoKeys.Pk, ScalarAttributeType.S),
            new(DynamoKeys.Sk, ScalarAttributeType.S),
            new(DynamoKeys.TenantPk, ScalarAttributeType.S),
            new(DynamoKeys.TenantSk, ScalarAttributeType.S),
            new(DynamoKeys.Gsi2Pk, ScalarAttributeType.S),
            new(DynamoKeys.Gsi2Sk, ScalarAttributeType.S),
        };
        var indexes = new List<GlobalSecondaryIndex>
        {
            Index(DynamoKeys.TenantIndex, DynamoKeys.TenantPk, DynamoKeys.TenantSk, ProjectionType.KEYS_ONLY),
            Index(DynamoKeys.WorkIndex, DynamoKeys.Gsi2Pk, DynamoKeys.Gsi2Sk, ProjectionType.KEYS_ONLY),
        };
        if (table.HasGsi1)
        {
            attributes.Add(new(DynamoKeys.Gsi1Pk, ScalarAttributeType.S));
            attributes.Add(new(DynamoKeys.Gsi1Sk, ScalarAttributeType.S));
            indexes.Add(Index(DynamoKeys.Gsi1Index, DynamoKeys.Gsi1Pk, DynamoKeys.Gsi1Sk, ProjectionType.ALL));
        }

        return new CreateTableRequest
        {
            TableName = tableName,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions = attributes,
            KeySchema = [new(DynamoKeys.Pk, KeyType.HASH), new(DynamoKeys.Sk, KeyType.RANGE)],
            GlobalSecondaryIndexes = indexes,
        };
    }

    private static GlobalSecondaryIndex Index(string name, string pk, string sk, ProjectionType projection) => new()
    {
        IndexName = name,
        KeySchema = [new(pk, KeyType.HASH), new(sk, KeyType.RANGE)],
        Projection = new Projection { ProjectionType = projection },
    };
}

/// <summary>Creates the local tables on start when <see cref="DynamoOptions.ProvisionTables"/> is set.</summary>
internal sealed class DynamoTableProvisioningService(IAmazonDynamoDB dynamo, IOptions<DynamoOptions> options, DynamoTableRegistry registry) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        options.Value.ProvisionTables ? DynamoTableProvisioner.EnsureTablesAsync(dynamo, options.Value, registry, cancellationToken) : Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
