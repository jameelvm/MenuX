using System.Text.Json;
using System.Text.Json.Nodes;

namespace MenuX.IntegrationTests.Api;

/// <summary>
/// The OpenAPI document (week 2 slice 5): generated from the endpoints, with the BFF cookie session, the
/// anti-forgery header on writes and the X-Tenant-Id header on tenant-scoped endpoints. The committed copy
/// <c>docs/api/openapi.v1.json</c> must match the generated one; regenerate it with
/// <c>MENUX_UPDATE_OPENAPI=1 dotnet test ...</c>.
/// </summary>
public sealed class OpenApiDocumentTests(PostgresFixture db) : IDisposable
{
    private static readonly string CommittedPath = Path.Combine(FindRepoRoot(), "docs", "api", "openapi.v1.json");
    private readonly ApiFactory _api = new(db);

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Document_describes_cookie_session_antiforgery_and_tenant_header()
    {
        var doc = await GetDocumentAsync();

        var schemes = doc["components"]!["securitySchemes"]!;
        Assert.Equal("apiKey", (string?)schemes["session"]!["type"]);
        Assert.Equal("cookie", (string?)schemes["session"]!["in"]);
        Assert.Equal("__Host-menux-session", (string?)schemes["session"]!["name"]);
        Assert.Equal("header", (string?)schemes["antiforgery"]!["in"]);
        Assert.Equal("X-XSRF-TOKEN", (string?)schemes["antiforgery"]!["name"]);

        // Tenant-scoped write: session + anti-forgery, X-Tenant-Id required, permission stated, error responses.
        var updateTenant = doc["paths"]!["/api/tenant"]!["put"]!;
        Assert.Equal(["antiforgery", "session"], SchemeNames(updateTenant));
        var tenantHeader = Assert.Single(updateTenant["parameters"]!.AsArray(), p => (string?)p!["name"] == "X-Tenant-Id")!;
        Assert.Equal("header", (string?)tenantHeader["in"]);
        Assert.True((bool?)tenantHeader["required"]);
        Assert.Contains("tenant.manage", (string?)updateTenant["description"], StringComparison.Ordinal);
        foreach (var status in new[] { "200", "400", "401", "403", "404" })
        {
            Assert.NotNull(updateTenant["responses"]![status]);
        }

        // Signed-in read without a tenant: session only, no tenant header.
        var me = doc["paths"]!["/api/me"]!["get"]!;
        Assert.Equal(["session"], SchemeNames(me));
        Assert.DoesNotContain(me["parameters"]?.AsArray() ?? [], p => (string?)p!["name"] == "X-Tenant-Id");
        Assert.NotNull(me["responses"]!["401"]);

        // Sign-in starts anonymously; liveness is not part of the API description.
        Assert.Null(doc["paths"]!["/bff/login"]!["get"]!["security"]);
        Assert.Null(doc["paths"]!["/health"]);

        // Every /api operation requires the session.
        foreach (var (path, item) in doc["paths"]!.AsObject().Where(p => p.Key.StartsWith("/api/", StringComparison.Ordinal)))
        {
            foreach (var (method, operation) in item!.AsObject())
            {
                Assert.True(SchemeNames(operation!).Contains("session"), $"{method.ToUpperInvariant()} {path} lacks the session requirement.");
            }
        }
    }

    [Fact]
    public async Task Committed_document_matches_the_generated_one()
    {
        var generated = (await GetDocumentAsync()).ToJsonString(new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n";
        if (Environment.GetEnvironmentVariable("MENUX_UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CommittedPath)!);
            await File.WriteAllTextAsync(CommittedPath, generated, TestContext.Current.CancellationToken);
        }

        Assert.True(File.Exists(CommittedPath), $"{CommittedPath} is missing. Run the tests with MENUX_UPDATE_OPENAPI=1 to create it.");
        var committed = (await File.ReadAllTextAsync(CommittedPath, TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");
        Assert.True(committed == generated, "docs/api/openapi.v1.json is out of date. Run the tests with MENUX_UPDATE_OPENAPI=1 and commit the result.");
    }

    private async Task<JsonNode> GetDocumentAsync()
    {
        using var client = _api.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var json = await client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken);
        return JsonNode.Parse(json)!;
    }

    private static List<string> SchemeNames(JsonNode operation) =>
        [.. (operation["security"]?.AsArray() ?? []).SelectMany(r => r!.AsObject().Select(kv => kv.Key)).Order(StringComparer.Ordinal)];

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root (CLAUDE.md) not found.");
    }
}
