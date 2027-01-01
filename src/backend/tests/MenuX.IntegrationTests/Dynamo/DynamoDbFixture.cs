using System.Text.RegularExpressions;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using MenuX.Catalog;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Tenancy;
using MenuX.Media;
using MenuX.Menus;
using MenuX.Publishing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.DynamoDb;

[assembly: AssemblyFixture(typeof(MenuX.IntegrationTests.Dynamo.DynamoDbFixture))]

namespace MenuX.IntegrationTests.Dynamo;

/// <summary>
/// DynamoDB Local (same image as compose.yaml) with the registered module tables, provisioned exactly as
/// the worker does locally. When the test run ends, the <b>TenantIndex coverage scan</b> (ADR-09, TI-3)
/// checks every table in the container: any item without correct <c>TENANT_PK</c>/<c>TENANT_SK</c> that
/// isn't on the platform-item allow-list fails the run.
/// </summary>
public sealed class DynamoDbFixture : IAsyncLifetime
{
    public const string TablePrefix = "it";

    private readonly DynamoDbContainer _container = new DynamoDbBuilder("amazon/dynamodb-local:3.3.2").Build();

    public string ServiceUrl => _container.GetConnectionString();

    public IAmazonDynamoDB Client { get; private set; } = null!;

    /// <summary>The running fixture (assembly fixtures start before any test), for the API and worker hosts.</summary>
    public static DynamoDbFixture Current { get; private set; } = null!;

    /// <summary>Host settings pointing at this container.</summary>
    public static IDictionary<string, string?> HostSettings => new Dictionary<string, string?>
    {
        ["Dynamo:ServiceUrl"] = Current.ServiceUrl,
        ["Dynamo:TablePrefix"] = TablePrefix,
        ["Dynamo:ProvisionTables"] = "false",
    };

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        Current = this;
        await using var services = Services();
        Client = DynamoClientFactory.Create(new DynamoOptions { ServiceUrl = ServiceUrl, TablePrefix = TablePrefix });
        await DynamoTableProvisioner.EnsureTablesAsync(
            Client, new DynamoOptions { ServiceUrl = ServiceUrl, TablePrefix = TablePrefix }, services.GetRequiredService<DynamoTableRegistry>());
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            var violations = await TenantCoverageScan.FindViolationsAsync(Client, TenantCoverageScan.PlatformItemAllowList);
            if (violations.Count > 0)
            {
                throw new InvalidOperationException(
                    $"TenantIndex coverage scan (ADR-09, TI-3) found {violations.Count} item(s) without correct tenant tags:\n"
                    + string.Join('\n', violations.Take(50)));
            }
        }
        finally
        {
            Client?.Dispose();
            await ContainerLogs.SaveAsync(_container, "dynamodb");
            await _container.DisposeAsync();
        }
    }

    /// <summary>The production registrations (DynamoDB + module tables) with a tenant context, for one test.</summary>
    public ServiceProvider Services()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Dynamo:ServiceUrl"] = _container.GetConnectionString(),
            ["Dynamo:TablePrefix"] = TablePrefix,
        }).Build();
        var services = new ServiceCollection();
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped<ITenantContextSetter>(sp => sp.GetRequiredService<TenantContext>());
        services.AddMenuXDynamo(configuration);
        services.AddCatalogModule().AddMenusModule().AddMediaModule().AddPublishingModule();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>A writer acting for <paramref name="tenantId"/> (the scope stays open with the provider).</summary>
    public static DynamoItemWriter WriterFor(ServiceProvider services, Guid? tenantId)
    {
        ArgumentNullException.ThrowIfNull(services);
        var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenantId, null));
        return scope.ServiceProvider.GetRequiredService<DynamoItemWriter>();
    }

    public static string Table(string logicalName) => $"{TablePrefix}-{logicalName}";
}

/// <summary>
/// The coverage scan (doc 07 §7.2, TI-3). Locally it scans whole tables (cheap); in AWS the monthly export
/// audit does the same (doc 07 §7.4). An item passes if <c>TENANT_PK</c> is <c>T#{guid}</c> and
/// <c>TENANT_SK</c> is exactly <c>{PK}|{SK}</c>, or if it matches the platform-item allow-list.
/// </summary>
public static partial class TenantCoverageScan
{
    /// <summary>Platform items that legitimately carry no tenant (table suffix, PK prefix). Empty so far.</summary>
    public static IReadOnlyList<(string TableSuffix, string PkPrefix)> PlatformItemAllowList { get; } = [];

    public static async Task<IReadOnlyList<string>> FindViolationsAsync(
        IAmazonDynamoDB client, IReadOnlyList<(string TableSuffix, string PkPrefix)> allowList, IReadOnlyCollection<string>? onlyTables = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(allowList);
        var violations = new List<string>();
        var tables = onlyTables ?? await ListTablesAsync(client);
        foreach (var table in tables)
        {
            Dictionary<string, AttributeValue>? start = null;
            do
            {
                var page = await client.ScanAsync(new ScanRequest { TableName = table, ExclusiveStartKey = start });
                foreach (var item in page.Items ?? [])
                {
                    var pk = item.GetValueOrDefault(DynamoKeys.Pk)?.S ?? "?";
                    var sk = item.GetValueOrDefault(DynamoKeys.Sk)?.S ?? "?";
                    if (allowList.Any(a => table.EndsWith(a.TableSuffix, StringComparison.Ordinal) && pk.StartsWith(a.PkPrefix, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    var tenantPk = item.GetValueOrDefault(DynamoKeys.TenantPk)?.S;
                    var tenantSk = item.GetValueOrDefault(DynamoKeys.TenantSk)?.S;
                    if (tenantPk is null || !TenantPartition().IsMatch(tenantPk))
                    {
                        violations.Add($"{table}: {pk} / {sk} — TENANT_PK missing or malformed");
                    }
                    else if (tenantSk != $"{pk}|{sk}")
                    {
                        violations.Add($"{table}: {pk} / {sk} — TENANT_SK missing or not PK|SK");
                    }
                }

                start = page.LastEvaluatedKey is { Count: > 0 } last ? last : null;
            }
            while (start is not null);
        }

        return violations;
    }

    private static async Task<List<string>> ListTablesAsync(IAmazonDynamoDB client)
    {
        var tables = new List<string>();
        string? start = null;
        do
        {
            var page = await client.ListTablesAsync(new ListTablesRequest { ExclusiveStartTableName = start });
            tables.AddRange(page.TableNames ?? []);
            start = page.LastEvaluatedTableName;
        }
        while (start is not null);

        return tables;
    }

    [GeneratedRegex("^T#[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")]
    private static partial Regex TenantPartition();
}
