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
    }
}
