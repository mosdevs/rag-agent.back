using System.Diagnostics;
using OpenTelemetry;

namespace CRA.Shared.Observability.Tracing;

// The .NET runtime and instrumentation versions use different URL tag names.
// Scrub at export time as well as enrichment, after all instrumentation ran.
internal sealed class HttpPrivacyProcessor : BaseProcessor<Activity>
{
    public override void OnEnd(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        activity.SetTag("http.url", null);
        activity.SetTag("url.full", null);
        activity.SetTag("url.query", null);
        // Native MassTransit 8 adds exception bodies/stack traces to immutable
        // events. Export processors honor Recorded, so discard only fault spans
        // containing these details rather than exporting private provider bodies.
        // Sanitized worker logs and native failure metrics still report failures.
        if (activity.Source.Name == "MassTransit")
        {
            activity.SetStatus(activity.Status);
            if (activity.Events.Any(activityEvent => activityEvent.Tags.Any(tag =>
                    tag.Key is "exception.message" or "exception.stacktrace")))
                activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }
}
