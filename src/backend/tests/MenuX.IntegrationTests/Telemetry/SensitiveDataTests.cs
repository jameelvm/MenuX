using System.Diagnostics;
using System.Net;
using MenuX.Identity.Endpoints;
using MenuX.Infrastructure.Telemetry;
using MenuX.IntegrationTests.Api;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MenuX.IntegrationTests.Telemetry;

/// <summary>
/// No personal data, credentials, tokens or request bodies in exported telemetry (doc 09; NFR-OPS-03),
/// and tenantId/correlationId on request telemetry.
/// </summary>
public sealed class SensitiveDataTests(PostgresFixture db)
{
    private const string Jwt = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiIxMjM0NTYifQ.c2lnbmF0dXJlLXZhbHVl";

    [Theory]
    [InlineData("contact jane.doe@example.com now", "contact [redacted] now")]
    [InlineData("Authorization: Bearer abc.DEF-123_~+/=", "Authorization: Bearer [redacted]")]
    [InlineData("token " + Jwt + " end", "token [redacted] end")]
    [InlineData("tenant 0193a000-0000-7000-8000-000000000001 ok", "tenant 0193a000-0000-7000-8000-000000000001 ok")]
    public void Free_text_is_scrubbed_of_emails_bearer_tokens_and_jwts(string input, string expected) =>
        Assert.Equal(expected, SensitiveData.Scrub(input));

    [Theory]
    [InlineData("password")]
    [InlineData("Email")]
    [InlineData("http.request.header.cookie")]
    [InlineData("access_token")]
    [InlineData("ClientSecret")]
    [InlineData("db.connection_string")]
    public void Values_under_sensitive_keys_are_redacted(string key) =>
        Assert.Equal(SensitiveData.Redacted, SensitiveData.RedactValue(key, "anything"));

    [Fact]
    public async Task Api_traffic_exports_no_personal_data_tokens_or_bodies_and_carries_tenant_and_correlation_ids()
    {
        var capture = new TelemetryCapture();
        using var api = new ApiFactory(db, services =>
        {
            capture.Register(services);
            // Real framework log lines inside the request ("Executing endpoint ...") to check the scopes on.
            services.AddLogging(b => b.AddFilter("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Information));
        });
        using var owner = await api.SignInAsync("privacy");
        var me = await owner.GetJsonAsync<IdentityEndpoints.MeResponse>("/api/me");
        var tenantId = await owner.CreateTenantAsync();

        // A body with recognisable content (must never appear in telemetry).
        const string BodyMarker = "Body-Marker-Legal-Name-7f3a";
        var update = await owner.SendAsync(HttpMethod.Put, "/api/tenant", tenantId, new { legalName = BodyMarker });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        var response = await owner.SendAsync(HttpMethod.Get, "/api/locations", tenantId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var correlationId = Assert.Single(response.Headers.GetValues("X-Correlation-Id"));

        // A careless log line inside the app is still redacted before export.
        var logger = api.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MenuX.Tests.Careless");
#pragma warning disable CA1848, CA2254 // deliberately unsafe logging to prove the redaction layer
        logger.LogWarning("User {Email} sent token {AccessToken} with header Bearer {Raw}", me.Email, Jwt, "abc123");
#pragma warning restore CA1848, CA2254

        var everything = capture.AllText().ToList();
        Assert.NotEmpty(everything);
        Assert.DoesNotContain(everything, t => t.Contains(me.Email, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(everything, t => t.Contains(BodyMarker, StringComparison.Ordinal));
        Assert.DoesNotContain(everything, t => t.Contains(Jwt, StringComparison.Ordinal));
        // A bare value under a harmless key ("Raw") can't be recognised as a secret; only the rendered
        // "Bearer ..." text is caught. The primary control is that MenuX code logs identifiers only.
        Assert.DoesNotContain(everything, t => t.Contains("Bearer abc123", StringComparison.Ordinal));
        Assert.DoesNotContain(everything, t => t.Contains("__Host-menux-session=", StringComparison.Ordinal));
        Assert.DoesNotContain(everything, t => t.Contains("__Host-XSRF-TOKEN=", StringComparison.Ordinal));
        var careless = Assert.Single(capture.Logs, l => l.Category == "MenuX.Tests.Careless");
        Assert.Contains(careless.Attributes, a => a.Key == "Email" && Equals(a.Value, SensitiveData.Redacted));
        Assert.Contains(careless.Attributes, a => a.Key == "AccessToken" && Equals(a.Value, SensitiveData.Redacted));

        // The request span: correlation ID = trace ID, tenant tag from the verified membership.
        var traceId = ActivityTraceId.CreateFromString(correlationId);
        var server = Assert.Single(capture.Trace(traceId), s => s.Kind == ActivityKind.Server);
        Assert.Equal(tenantId.ToString(), server.Tag(MenuXTelemetry.Keys.TenantId));
        Assert.Equal("/api/locations", server.Tag("http.route"));

        // Request logs carry tenantId and correlationId.
        var requestLogs = capture.Logs.Where(l => l.TraceId == traceId).ToList();
        Assert.NotEmpty(requestLogs);
        Assert.All(requestLogs, l =>
        {
            Assert.Equal(correlationId, l.Scope(MenuXTelemetry.Keys.LogCorrelationId));
            Assert.Equal(tenantId, l.Scope(MenuXTelemetry.Keys.LogTenantId));
        });
    }
}
