using MenuX.Infrastructure.Web;
using MenuX.Tenancy;
using MenuX.Tenancy.Deletion;
using MenuX.Host.Api.Bff;
using MenuX.Host.Api.Tenancy;
using MenuX.Host.Api.OpenApi;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Telemetry;
using MenuX.Tenancy.Endpoints;
using MenuX.Identity.Endpoints;
using MenuX.Audit.Endpoints;
using MenuX.Catalog.Endpoints;
using MenuX.Identity;
using MenuX.Catalog;
using MenuX.Menus;
using MenuX.Publishing;
using MenuX.Media;
using MenuX.Media.Endpoints;
using MenuX.Infrastructure.Storage;
using MenuX.Notifications;
using MenuX.Audit;
using MenuX.Menus.Endpoints;
using MenuX.Publishing.Endpoints;

var builder = WebApplication.CreateBuilder(args);

// OpenTelemetry: traces, metrics and logs over OTLP (Aspire Dashboard locally; ADOT → CloudWatch/X-Ray later).
builder.Services.AddMenuXTelemetry(builder.Configuration, "menux-api");
builder.Services.AddMenuXOpenApi();

// PostgreSQL as the application role (no BYPASSRLS), one transaction per request (doc 09 §4.2).
builder.Services.AddMenuXPersistence(sp =>
    sp.GetRequiredService<IConfiguration>().GetConnectionString("App")
    ?? throw new InvalidOperationException("ConnectionStrings:App is not configured."));
// DynamoDB (DynamoDB Local until the final AWS phase); DynamoItemWriter is the only write path (ADR-09).
builder.Services.AddMenuXDynamo(builder.Configuration);
// S3 (LocalStack until the final AWS phase): presigned uploads and upload checks; the worker owns the buckets.
builder.Services.AddMenuXS3(builder.Configuration);
builder.Services.Configure<TenancyOptions>(builder.Configuration.GetSection(TenancyOptions.Section));
// The grace period shown to the owner; the worker applies it. Set the same value for both hosts.
builder.Services.Configure<TenantDeletionOptions>(builder.Configuration.GetSection(TenantDeletionOptions.Section));
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<MenuX.Identity.Contracts.IMembershipCache, MembershipCache>();
builder.Services.AddSingleton<MenuX.Tenancy.Contracts.ITenantStateCache, TenantStateCache>();

builder.Services
    .AddTenancyModule()
    .AddIdentityModule()
    .AddCatalogModule()
    .AddMenusModule()
    .AddPublishingModule()
    .AddMediaModule()
    .AddNotificationsModule()
    .AddAuditModule();

// Tenant Deletion Monitor: its own read-only login, never the worker's (D8-7).
builder.Services.AddDeletionMonitor(sp =>
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Monitor") is { Length: > 0 } monitor
        ? monitor
        : throw new InvalidOperationException("ConnectionStrings:Monitor is not configured."));

// Admin BFF: server-side OIDC (Keycloak locally, Cognito in AWS) + HttpOnly session cookie (ADR-06).
builder.Services.AddMenuXBff(builder.Configuration);

// Shared admin API limits (D6-21): PostgreSQL counters, so they hold across API instances.
builder.Services.AddMenuXRateLimits();

var app = builder.Build();

app.UseMenuXCorrelation();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<TenantResolutionMiddleware>();
app.UseMenuXTenantTelemetry();
app.UseMenuXRateLimits();

if (app.Environment.IsDevelopment())
{
    // OpenAPI document at /openapi/v1.json (committed copy: docs/api/openapi.v1.json).
    app.MapOpenApi().AllowAnonymous();
}

// Liveness only.
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous().ExcludeFromDescription();
app.MapBff();

// Admin API: authenticated; writes need the anti-forgery token and pass the tenant-status gate;
// one transaction per request, committed only on success.
var api = app.MapGroup("/api")
    .RequireAuthorization()
    .AddEndpointFilter(ApiPipelineFilters.GuardWrites)
    .AddEndpointFilter(ApiPipelineFilters.CommitOnSuccess);
api.MapTenancyEndpoints();
api.MapSuperAdminBusinessEndpoints();
api.MapSuperAdminDeletionEndpoints();
api.MapIdentityEndpoints();
api.MapAuditEndpoints();
api.MapCatalogEndpoints();
api.MapMenuEndpoints();
api.MapPublishingEndpoints();
api.MapMediaEndpoints();

app.Run();

/// <summary>Entry point; public so integration tests can use WebApplicationFactory.</summary>
public partial class Program;
