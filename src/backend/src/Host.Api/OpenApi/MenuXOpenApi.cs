using MenuX.Host.Api.Bff;
using MenuX.Host.Api.Tenancy;
using MenuX.Infrastructure.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace MenuX.Host.Api.OpenApi;

/// <summary>
/// OpenAPI document for the admin API (week 2 slice 5), generated from the endpoints. Authentication is a
/// BFF cookie session (ADR-06): no bearer tokens reach the browser. State-changing requests also need the
/// anti-forgery header. Tenant-scoped endpoints need <c>X-Tenant-Id</c> with a verified membership.
/// Served at <c>/openapi/v1.json</c> in Development only; the committed copy is <c>docs/api/openapi.v1.json</c>.
/// </summary>
public static class MenuXOpenApi
{
    public const string DocumentName = "v1";
    public const string SessionScheme = "session";
    public const string AntiforgeryScheme = "antiforgery";

    private static readonly HashSet<string> UnsafeMethods = new(StringComparer.OrdinalIgnoreCase) { "POST", "PUT", "PATCH", "DELETE" };

    public static IServiceCollection AddMenuXOpenApi(this IServiceCollection services) =>
        services.AddOpenApi(DocumentName, options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info = new OpenApiInfo
                {
                    Title = "MenuX Admin API",
                    Version = "v1",
                    Description =
                        "Admin API for the MenuX back office. Sign in through `GET /bff/login`; the browser then sends the " +
                        "HttpOnly session cookie automatically. Writes need the `X-XSRF-TOKEN` header (value of the " +
                        "`__Host-XSRF-TOKEN` cookie issued by `GET /bff/session`). Tenant-scoped endpoints need `X-Tenant-Id`. " +
                        "Errors use RFC 9457 problem details.",
                };
                document.Servers = [];
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>(StringComparer.Ordinal)
                {
                    [SessionScheme] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.ApiKey,
                        In = ParameterLocation.Cookie,
                        Name = BffAuthentication.SessionCookieName,
                        Description = "BFF session cookie set after sign-in (HttpOnly, Secure, SameSite=Strict; holds no tokens readable by the browser).",
                    },
                    [AntiforgeryScheme] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.ApiKey,
                        In = ParameterLocation.Header,
                        Name = AntiforgeryValidation.HeaderName,
                        Description = $"Anti-forgery token for POST/PUT/PATCH/DELETE: the value of the {AntiforgeryValidation.RequestTokenCookie} cookie.",
                    },
                };
                return Task.CompletedTask;
            });

            options.AddOperationTransformer((operation, context, _) =>
            {
                var metadata = context.Description.ActionDescriptor.EndpointMetadata;
                var method = context.Description.HttpMethod ?? "GET";
                var requiresAuth = metadata.OfType<IAuthorizeData>().Any() && !metadata.OfType<IAllowAnonymous>().Any();
                operation.Responses ??= [];

                if (requiresAuth)
                {
                    var requirement = new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference(SessionScheme, context.Document)] = [],
                    };
                    if (UnsafeMethods.Contains(method))
                    {
                        requirement[new OpenApiSecuritySchemeReference(AntiforgeryScheme, context.Document)] = [];
                        AddProblem(operation, "403", "Missing or invalid anti-forgery token, the business is read-only (suspended or being deleted), or the action isn't allowed.");
                    }

                    operation.Security = [requirement];
                    AddProblem(operation, "401", "Not signed in, or the session has expired.");
                }

                if (metadata.OfType<TenantScopedEndpoint>().FirstOrDefault() is { } tenantScoped)
                {
                    operation.Parameters ??= [];
                    operation.Parameters.Add(new OpenApiParameter
                    {
                        Name = TenantResolutionMiddleware.TenantHeader,
                        In = ParameterLocation.Header,
                        Required = true,
                        Description = "The selected tenant. The signed-in user must have an active membership in it.",
                        Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" },
                    });
                    AddProblem(operation, "400", "No tenant selected (X-Tenant-Id missing or not a tenant ID), or invalid input.");
                    AddProblem(operation, "404", "Not found. A tenant the user doesn't belong to also answers 404, so its existence isn't revealed.");
                    if (tenantScoped.Permission is { } permission)
                    {
                        AddProblem(operation, "403", $"Missing permission `{permission}` in the selected tenant (or a write was refused).");
                        operation.Description = $"Requires permission `{permission}`.";
                    }
                }

                return Task.CompletedTask;
            });
        });

    private static void AddProblem(OpenApiOperation operation, string status, string description)
    {
        if (operation.Responses!.TryGetValue(status, out var existing) && existing is OpenApiResponse response)
        {
            response.Description = description;
            return;
        }

        operation.Responses[status] = new OpenApiResponse
        {
            Description = description,
            Content = new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal)
            {
                ["application/problem+json"] = new OpenApiMediaType(),
            },
        };
    }
}
