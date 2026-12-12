using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Infrastructure.Rag;
using Xunit;

namespace CRA.ChatService.Tests.Contracts;

public sealed class RagTelemetryTests
{
    private static readonly string[] ExpectedTokens = ["private-answer"];
    [Theory]
    [InlineData("completed", "completed", ActivityStatusCode.Ok)]
    [InlineData("truncated", "incomplete", ActivityStatusCode.Error)]
    [InlineData("cancelled", "cancelled", ActivityStatusCode.Unset)]
    [InlineData("abandoned", "incomplete", ActivityStatusCode.Error)]
    public async Task Streaming_telemetry_records_final_outcome_without_content_or_identity(
        string scenario, string expectedOutcome, ActivityStatusCode expectedStatus)
    {
        using var parent = new Activity("test-request").Start();
        var spans = new ConcurrentQueue<Activity>();
        using var activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "CRA.RagChatbot",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { if (activity.TraceId == parent.TraceId) spans.Enqueue(activity); }
        };
        ActivitySource.AddActivityListener(activities);
        var durations = new ConcurrentQueue<(double Value, KeyValuePair<string, object?>[] Tags)>();
        var counts = new ConcurrentQueue<(long Value, KeyValuePair<string, object?>[] Tags)>();
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "CRA.RagChatbot" &&
                instrument.Name is "cra_rag_pipeline_duration_seconds" or "cra_rag_requests_total")
                listener.EnableMeasurementEvents(instrument);
        };
        metrics.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            if (Activity.Current?.TraceId == parent.TraceId) durations.Enqueue((value, tags.ToArray()));
        });
        metrics.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            if (Activity.Current?.TraceId == parent.TraceId) counts.Enqueue((value, tags.ToArray()));
        });
        metrics.Start();
        using var cancellation = new CancellationTokenSource();
        using var handler = new StreamHandler(scenario, cancellation);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://rag.test.invalid") };
        var client = new RagHttpClient(http, new Caller());
        var request = new RagRequest(Guid.NewGuid(), Guid.NewGuid(), "private-question", [Guid.NewGuid()]);
        var tokens = new List<string>();
        async Task ConsumeAsync()
        {
            await foreach (var token in client.StreamAsync(request, cancellation.Token).ConfigureAwait(true))
            {
                tokens.Add(token);
                if (scenario == "abandoned") break;
            }
        }

        if (scenario == "truncated") await Assert.ThrowsAsync<InvalidDataException>(ConsumeAsync).ConfigureAwait(true);
        else if (scenario == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(ConsumeAsync).ConfigureAwait(true);
        else await ConsumeAsync().ConfigureAwait(true);

        if (scenario != "cancelled") Assert.Equal(ExpectedTokens, tokens);
        var duration = Assert.Single(durations);
        Assert.True(duration.Value >= 0);
        Assert.Equal(new KeyValuePair<string, object?>("outcome", expectedOutcome), Assert.Single(duration.Tags));
        var count = Assert.Single(counts);
        Assert.Equal(1, count.Value);
        Assert.Equal(duration.Tags, count.Tags);
        var span = Assert.Single(spans);
        Assert.Equal("rag.remote.ask", span.OperationName);
        Assert.Equal(parent.TraceId, span.TraceId);
        Assert.Equal(parent.SpanId, span.ParentSpanId);
        Assert.Equal(expectedStatus, span.Status);
        Assert.Equal(new KeyValuePair<string, object?>("outcome", expectedOutcome), Assert.Single(span.TagObjects));
        Assert.Empty(span.Events);
    }

    private sealed class Caller : ICallerContext
    {
        public string AccessToken => "private-jwt";
    }

    private sealed class StreamHandler(string scenario, CancellationTokenSource cancellation) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (scenario == "cancelled")
            {
                cancellation.Cancel();
                return Task.FromCanceled<HttpResponseMessage>(cancellationToken);
            }
            var wire = "data: {\"token\":\"private-answer\"}\n\n";
            if (scenario is "completed" or "abandoned") wire += "data: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(wire, Encoding.UTF8, "text/event-stream")
            });
        }
    }
}
