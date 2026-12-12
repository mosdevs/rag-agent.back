using System.Collections.Concurrent;
using System.Diagnostics;
using CRA.Shared.Observability.Tracing;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;
using Xunit;

namespace CRA.ChatService.Tests.Contracts;

public sealed class MessagingTracingTests
{
    [Fact]
    public async Task Native_MassTransit_send_and_consume_preserve_the_restored_durable_trace()
    {
        using var capture = new CaptureProcessor();
        var builder = Sdk.CreateTracerProviderBuilder();
        builder.ConfigureServices(services => services.Configure<OtlpExporterOptions>(options =>
        {
            options.Endpoint = new Uri("http://127.0.0.1:1");
            options.TimeoutMilliseconds = 100;
        }));
        builder.ConfigureTracing("messaging-contract-test", tracing => tracing.AddProcessor(capture));
        using var provider = builder.Build();
        var received = new TaskCompletionSource<ActivityContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders());
        services.AddMassTransit(bus => bus.UsingInMemory((_, transport) =>
            transport.ReceiveEndpoint("phase7-tracing-" + Guid.NewGuid().ToString("N"), endpoint =>
                endpoint.Handler<TraceProbe>(_ =>
                {
                    received.TrySetResult(Activity.Current?.Context ?? default);
                    return Task.CompletedTask;
                }))));
        var serviceProvider = services.BuildServiceProvider();
        await using var servicesLifetime = serviceProvider.ConfigureAwait(true);
        var bus = serviceProvider.GetRequiredService<IBusControl>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await bus.StartAsync(deadline.Token).ConfigureAwait(true);
        try
        {
            string? traceParent;
            ActivityTraceId originalTrace;
            using (var request = new Activity("gateway-request").SetIdFormat(ActivityIdFormat.W3C).Start())
            {
                // Model a sampled HTTP root; OTel's parent-based sampler otherwise
                // correctly propagates this manually created unsampled Activity.
                request.ActivityTraceFlags |= ActivityTraceFlags.Recorded;
                originalTrace = request.TraceId;
                traceParent = DurableTraceContext.Capture();
            }
            using (var dispatch = DurableTraceContext.Start("chat.outbox.dispatch", traceParent))
            {
                Assert.NotNull(dispatch);
                Assert.Equal(originalTrace, dispatch.TraceId);
                Assert.True(dispatch.IsAllDataRequested);
                Assert.True(dispatch.Recorded);
                Assert.Same(dispatch, Activity.Current);
                await bus.Publish(new TraceProbe(Guid.NewGuid()), deadline.Token).ConfigureAwait(true);
            }
            var consumed = await received.Task.WaitAsync(deadline.Token).ConfigureAwait(true);
            Assert.True(originalTrace == consumed.TraceId, "Original: " + originalTrace + " consumed: " + consumed.TraceId +
                "; spans: " + string.Join(", ", capture.Spans.Select(span => span.Source + "/" + span.Kind + "/" + span.TraceId)));
            await bus.StopAsync(deadline.Token).ConfigureAwait(true);
            var spans = capture.Spans.Where(span => span.TraceId == originalTrace).ToArray();
            Assert.Contains(spans, span => span.Source == "MassTransit" && span.Kind == ActivityKind.Producer);
            Assert.Contains(spans, span => span.Source == "MassTransit" && span.Kind == ActivityKind.Consumer);
        }
        finally { await bus.StopAsync(CancellationToken.None).ConfigureAwait(true); }
    }

    private sealed class CaptureProcessor : BaseProcessor<Activity>
    {
        public ConcurrentQueue<(ActivityTraceId TraceId, string Source, ActivityKind Kind)> Spans { get; } = new();
        public override void OnEnd(Activity activity) => Spans.Enqueue((activity.TraceId, activity.Source.Name, activity.Kind));
    }
}

public sealed record TraceProbe(Guid MessageId);
