using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace MenuX.IntegrationTests.Telemetry;

/// <summary>A finished span as an exporter would see it (after the redaction processor).</summary>
public sealed record CapturedSpan(
    string Source, string Name, ActivityKind Kind, ActivityTraceId TraceId, ActivitySpanId SpanId, ActivitySpanId ParentSpanId,
    IReadOnlyDictionary<string, object?> Tags, ActivityStatusCode Status, string? StatusDescription)
{
    public string? Tag(string key) => Tags.TryGetValue(key, out var value) ? value?.ToString() : null;
}

/// <summary>A log record as an exporter would see it (after the redaction processor), including scopes.</summary>
public sealed record CapturedLog(
    string Category, string? FormattedMessage, string? Body, ActivityTraceId TraceId,
    IReadOnlyList<KeyValuePair<string, object?>> Attributes, IReadOnlyList<KeyValuePair<string, object?>> Scopes)
{
    public object? Scope(string key) => Scopes.LastOrDefault(s => s.Key == key).Value;

    /// <summary>Every exported string value of this record.</summary>
    public IEnumerable<string> AllText() =>
        new[] { FormattedMessage, Body }.Concat(Attributes.Select(a => a.Value?.ToString())).Concat(Scopes.Select(s => s.Value?.ToString()))
            .Where(v => v is not null)!;
}

/// <summary>
/// Captures exported telemetry in tests. The processors are registered after the application's own
/// setup, so they run after the redaction processors, like a real exporter.
/// </summary>
public sealed class TelemetryCapture
{
    public ConcurrentQueue<CapturedSpan> Spans { get; } = new();

    public ConcurrentQueue<CapturedLog> Logs { get; } = new();

    public void Register(IServiceCollection services)
    {
        services.ConfigureOpenTelemetryTracerProvider(b => b.AddProcessor(new SpanProcessor(this)));
        services.ConfigureOpenTelemetryLoggerProvider(b => b.AddProcessor(new LogProcessor(this)));
    }

    public IReadOnlyList<CapturedSpan> Trace(ActivityTraceId traceId) => [.. Spans.Where(s => s.TraceId == traceId)];

    /// <summary>Every exported string of every span and log (for sensitive-data checks).</summary>
    public IEnumerable<string> AllText() =>
        Spans.SelectMany(s => s.Tags.Values.Select(v => v?.ToString()).Append(s.StatusDescription).Append(s.Name))
            .Where(v => v is not null).Select(v => v!)
            .Concat(Logs.SelectMany(l => l.AllText()));

    private sealed class SpanProcessor(TelemetryCapture capture) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data) => capture.Spans.Enqueue(new CapturedSpan(
            data.Source.Name, data.DisplayName, data.Kind, data.TraceId, data.SpanId, data.ParentSpanId,
            data.TagObjects.GroupBy(t => t.Key).ToDictionary(g => g.Key, g => g.Last().Value),
            data.Status, data.StatusDescription));
    }

    private sealed class LogProcessor(TelemetryCapture capture) : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord data)
        {
            var scopes = new List<KeyValuePair<string, object?>>();
            data.ForEachScope(static (scope, list) =>
            {
                foreach (var item in scope)
                {
                    list.Add(item);
                }
            }, scopes);
            capture.Logs.Enqueue(new CapturedLog(
                data.CategoryName ?? string.Empty, data.FormattedMessage, data.Body, data.TraceId,
                [.. data.Attributes ?? []], scopes));
        }
    }
}
