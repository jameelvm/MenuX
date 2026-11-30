using System.Diagnostics;
using MenuX.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace MenuX.Infrastructure.Telemetry;

public static class TelemetryServiceCollectionExtensions
{
    /// <summary>Configuration key of the standard OTLP endpoint variable; no endpoint = no exporter.</summary>
    public const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>
    /// OpenTelemetry for both hosts (NFR-OPS-03): traces (MenuX, ASP.NET Core, HttpClient, Npgsql), metrics
    /// (MenuX, ASP.NET Core, HttpClient) and logs with scopes. Export is plain OTLP, configured by the
    /// standard <c>OTEL_EXPORTER_OTLP_*</c> settings: the Aspire Dashboard locally, the AWS Distro for
    /// OpenTelemetry collector (→ CloudWatch/X-Ray) in week 11 — no AWS-specific code here. Sensitive data
    /// is redacted before any exporter runs (<see cref="SensitiveData"/>).
    /// </summary>
    public static IServiceCollection AddMenuXTelemetry(this IServiceCollection services, IConfiguration configuration, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var otel = services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName,
                serviceNamespace: "menux",
                serviceVersion: typeof(TelemetryServiceCollectionExtensions).Assembly.GetName().Version?.ToString()))
            .WithTracing(tracing => tracing
                .AddProcessor(new SensitiveDataActivityProcessor()) // first: runs before every exporter
                .AddSource(MenuXTelemetry.SourceName)
                .AddAspNetCoreInstrumentation(options =>
                {
                    // Liveness probes are noise; exceptions are not recorded on spans (messages may contain data).
                    options.Filter = context => !context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase);
                    options.RecordException = false;
                })
                .AddHttpClientInstrumentation(options => options.RecordException = false)
                .AddNpgsql())
            .WithMetrics(metrics => metrics
                .AddMeter(MenuXTelemetry.SourceName)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation())
            .WithLogging(
                logging => logging.AddProcessor(new SensitiveDataLogProcessor()),
                options =>
                {
                    options.IncludeScopes = true;          // tenantId, correlationId
                    options.IncludeFormattedMessage = true;
                    options.ParseStateValues = true;
                });

        if (!string.IsNullOrWhiteSpace(configuration[OtlpEndpointKey]))
        {
            otel.UseOtlpExporter();
        }

        return services;
    }

    /// <summary>
    /// Outermost API middleware: the correlation ID (= trace ID) goes into the log scope and the
    /// <c>X-Correlation-Id</c> response header, so a user-reported problem can be found in the traces.
    /// </summary>
    public static IApplicationBuilder UseMenuXCorrelation(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            var correlationId = Activity.Current?.TraceId.ToHexString() ?? context.TraceIdentifier;
            context.Response.OnStarting(() =>
            {
                context.Response.Headers["X-Correlation-Id"] = correlationId;
                return Task.CompletedTask;
            });

            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MenuX.Request");
            using (logger.BeginScope(new Dictionary<string, object?> { [MenuXTelemetry.Keys.LogCorrelationId] = correlationId }))
            {
                await next(context).ConfigureAwait(false);
            }
        });
    }

    /// <summary>
    /// After tenant resolution: tags the request span with the tenant and adds <c>tenantId</c> to the log
    /// scope. The tenant comes from the verified membership (ITenantContext), never from the raw header.
    /// </summary>
    public static IApplicationBuilder UseMenuXTenantTelemetry(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            if (context.RequestServices.GetRequiredService<ITenantContext>().TenantId is not Guid tenantId)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            Activity.Current?.SetTag(MenuXTelemetry.Keys.TenantId, tenantId.ToString());
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MenuX.Request");
            using (logger.BeginScope(new Dictionary<string, object?> { [MenuXTelemetry.Keys.LogTenantId] = tenantId }))
            {
                await next(context).ConfigureAwait(false);
            }
        });
    }

    /// <summary>
    /// Runs polling work (outbox SELECT, SQS long-poll) without creating spans, so idle loops don't flood
    /// the traces. Work done after something was found runs outside the scope and is traced.
    /// </summary>
    public static IDisposable SuppressPollingSpans() => SuppressInstrumentationScope.Begin();
}

/// <summary>Helpers for MenuX spans.</summary>
public static class ActivityExtensions
{
    /// <summary>Marks the span failed with the exception type only (messages can contain data).</summary>
    public static void RecordFailure(this Activity? activity, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
        activity?.SetTag(MenuXTelemetry.Keys.ErrorType, exception.GetType().FullName);
    }
}
