using System.Diagnostics;
using OpenTelemetry.Context.Propagation;

namespace MenuX.Infrastructure.Telemetry;

/// <summary>
/// Carries the trace context across the outbox and SQS (W3C <c>traceparent</c>/<c>tracestate</c>), so one
/// trace runs from the request through the relay into the handler. Baggage is deliberately NOT propagated:
/// it could carry client-supplied values into messages. This is the single place to change the format
/// (e.g. an X-Ray propagator in week 11; the ADOT collector also accepts W3C IDs).
/// </summary>
public static class TracePropagation
{
    public const string TraceParent = "traceparent";
    public const string TraceState = "tracestate";

    private static readonly TraceContextPropagator Propagator = new();

    /// <summary>The W3C header values for the context, or nulls when there is no valid context.</summary>
    public static (string? TraceParent, string? TraceState) Inject(ActivityContext context)
    {
        if (context == default)
        {
            return (null, null);
        }

        var carrier = new Dictionary<string, string>(StringComparer.Ordinal);
        Propagator.Inject(new PropagationContext(context, default), carrier, static (c, k, v) => c[k] = v);
        return (carrier.GetValueOrDefault(TraceParent), carrier.GetValueOrDefault(TraceState));
    }

    /// <summary>The parent context from W3C values (default when absent or invalid).</summary>
    public static ActivityContext Extract(string? traceParent, string? traceState)
    {
        if (string.IsNullOrEmpty(traceParent))
        {
            return default;
        }

        var carrier = new Dictionary<string, string>(StringComparer.Ordinal) { [TraceParent] = traceParent };
        if (!string.IsNullOrEmpty(traceState))
        {
            carrier[TraceState] = traceState;
        }

        return Propagator.Extract(default, carrier, static (c, k) => c.TryGetValue(k, out var v) ? [v] : []).ActivityContext;
    }
}
