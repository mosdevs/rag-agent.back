using System.Collections.Concurrent;
using System.Diagnostics;
using CRA.Shared.Observability.Tracing;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;
using Xunit;

namespace CRA.Shared.Observability.Tests;

public sealed class TracingPrivacyTests
{
    [Fact]
    public void Exported_spans_remove_legacy_and_native_url_tags_while_preserving_trace_context()
    {
        using var capture = new CaptureProcessor();
        var builder = Sdk.CreateTracerProviderBuilder();
        builder.ConfigureServices(services => services.Configure<OtlpExporterOptions>(options =>
        {
            options.Endpoint = new Uri("http://127.0.0.1:1");
            options.TimeoutMilliseconds = 100;
        }));
        builder.ConfigureTracing("transport-test", tracing => tracing.AddProcessor(capture));
        using var provider = builder.Build();
        using var parent = new Activity("request").SetParentId("00-0123456789abcdef0123456789abcdef-0123456789abcdef-01").Start();
        using (var activity = TracingConfiguration.ActivitySourceInstance.StartActivity("http-request", ActivityKind.Client))
        {
            Assert.NotNull(activity);
            activity.SetTag("http.url", "https://upstream.test/ask?access_token=private-legacy-token");
            activity.SetTag("url.full", "https://upstream.test/ask?access_token=private-native-token");
            activity.SetTag("url.query", "question=private-question");
            activity.SetTag("http.request.method", "POST");
        }

        var snapshot = Assert.Single(capture.Spans);
        Assert.Equal(parent.TraceId, snapshot.TraceId);
        Assert.Equal(parent.SpanId, snapshot.ParentSpanId);
        Assert.Equal(ActivityIdFormat.W3C, snapshot.Format);
        Assert.Equal("POST", snapshot.Tags["http.request.method"]);
        Assert.False(snapshot.Tags.ContainsKey("http.url"));
        Assert.False(snapshot.Tags.ContainsKey("url.full"));
        Assert.False(snapshot.Tags.ContainsKey("url.query"));
    }

    private sealed class CaptureProcessor : BaseProcessor<Activity>
    {
        internal ConcurrentQueue<SpanSnapshot> Spans { get; } = new();
        public override void OnEnd(Activity data) => Spans.Enqueue(new(data.TraceId, data.ParentSpanId, data.IdFormat,
            data.TagObjects.ToDictionary(tag => tag.Key, tag => tag.Value)));
    }

    private sealed record SpanSnapshot(ActivityTraceId TraceId, ActivitySpanId ParentSpanId, ActivityIdFormat Format,
        IReadOnlyDictionary<string, object?> Tags);
}
