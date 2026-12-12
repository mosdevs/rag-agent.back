using System.Diagnostics;

namespace CRA.Shared.Observability.Tracing;

/// <summary>Persists only fixed-size W3C identity across a durable work boundary.</summary>
public static class DurableTraceContext
{
    public const int MaxLength = 55;

    /// <summary>Captures no baggage, vendor state, caller headers or business payload.</summary>
    public static string? Capture() => Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity
        && activity.Id is { Length: MaxLength } parent ? parent : null;

    /// <summary>Resumes after a process restart; legacy work without context starts a new trace.</summary>
    public static Activity? Start(string operationName, string? traceParent)
    {
        var parent = traceParent is { Length: MaxLength } &&
            ActivityContext.TryParse(traceParent, traceState: null, isRemote: true, out var parsed) ? parsed : default;
        return TracingConfiguration.ActivitySourceInstance.StartActivity(operationName, ActivityKind.Internal, parent);
    }
}
