using System.Diagnostics;
using CRA.Shared.Observability.Tracing;
using Xunit;

namespace CRA.Shared.Observability.Tests;

public sealed class DurableTraceContextTests
{
    [Fact]
    public void Durable_work_resumes_original_trace_without_business_baggage_or_vendor_state()
    {
        using var listener = CreateListener();
        string? traceParent;
        ActivityTraceId traceId;
        ActivitySpanId spanId;
        using (var request = new Activity("http-request").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            request.AddBaggage("private-user", "owner-secret");
            request.TraceStateString = "vendor=private-state";
            traceId = request.TraceId;
            spanId = request.SpanId;
            traceParent = DurableTraceContext.Capture();
            Assert.NotNull(traceParent);
            Assert.Equal(55, traceParent.Length);
        }

        Assert.Null(Activity.Current);
        using var dispatched = DurableTraceContext.Start("outbox.dispatch", traceParent);
        Assert.NotNull(dispatched);
        Assert.Equal(traceId, dispatched.TraceId);
        Assert.Equal(spanId, dispatched.ParentSpanId);
        Assert.True(dispatched.HasRemoteParent);
        Assert.Empty(dispatched.Baggage);
        Assert.Null(dispatched.TraceStateString);
        Assert.Empty(dispatched.TagObjects);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("malformed")]
    [InlineData("oversized")]
    public void Legacy_or_invalid_context_does_not_prevent_dispatch_or_become_a_trace_parent(string scenario)
    {
        using var listener = CreateListener();
        var supplied = scenario switch { "legacy" => null, "oversized" => new string('a', 56), _ => new string('x', 55) };
        using var dispatched = DurableTraceContext.Start("outbox.dispatch", supplied);
        Assert.NotNull(dispatched);
        Assert.Equal(default, dispatched.ParentSpanId);
        Assert.False(dispatched.HasRemoteParent);
    }

    [Fact]
    public void Capture_without_an_activity_keeps_legacy_rows_nullable()
    {
        Assert.Null(Activity.Current);
        Assert.Null(DurableTraceContext.Capture());
    }

    private static ActivityListener CreateListener()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "CRA.RagChatbot",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
