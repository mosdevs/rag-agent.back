using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace CRA.Shared.Observability.Tracing;

/// <summary>
/// Configuration for distributed tracing.
/// </summary>
public static class TracingConfiguration
{
    private static readonly ActivitySource ActivitySource = new("CRA.RagChatbot");

    /// <summary>
    /// Gets the shared ActivitySource for manual instrumentation.
    /// </summary>
    public static ActivitySource ActivitySourceInstance => ActivitySource;

    /// <summary>
    /// Configures OpenTelemetry tracing.
    /// </summary>
    /// <param name="builder">The OpenTelemetry builder.</param>
    /// <param name="serviceName">The service name.</param>
    /// <param name="configure">Optional additional configuration.</param>
    public static void ConfigureTracing(
        this TracerProviderBuilder builder,
        string serviceName,
        Action<TracerProviderBuilder>? configure = null)
    {
        builder
            .SetResourceBuilder(ResourceBuilder.CreateDefault()
                .AddService(serviceName)
                .AddAttributes(new Dictionary<string, object>
                {
                    ["service.namespace"] = "CRA",
                    ["deployment.environment"] = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development"
                }))
            .AddAspNetCoreInstrumentation(options =>
            {
                options.RecordException = false;
                options.Filter = context => !IsHealthCheckPath(context.Request.Path);
            })
            .AddHttpClientInstrumentation(options =>
            {
                options.RecordException = false;
            })
            .AddEntityFrameworkCoreInstrumentation(options =>
            {
                options.SetDbStatementForText = false;
                options.SetDbStatementForStoredProcedure = false;
            })
            .AddMassTransitInstrumentation()
            .AddSource(ActivitySource.Name)
            .AddOtlpExporter();

        configure?.Invoke(builder);
    }

    private static bool IsHealthCheckPath(PathString path)
    {
        return path.StartsWithSegments("/health") || path.StartsWithSegments("/ready") || path.StartsWithSegments("/live");
    }

    /// <summary>
    /// Starts a new activity for the RAG pipeline.
    /// </summary>
    public static Activity? StartRagPipelineActivity(string operationName, Guid? correlationId = null)
    {
        var activity = ActivitySource.StartActivity(operationName, ActivityKind.Internal);
        if (correlationId.HasValue)
        {
            activity?.SetTag("correlation.id", correlationId.Value.ToString());
        }
        return activity;
    }

    /// <summary>
    /// Starts a new activity for embedding generation.
    /// </summary>
    public static Activity? StartEmbeddingActivity(string model, int inputCount)
    {
        var activity = ActivitySource.StartActivity("embedding.generate", ActivityKind.Client);
        activity?.SetTag("model", model);
        activity?.SetTag("input.count", inputCount);
        return activity;
    }

    /// <summary>
    /// Starts a new activity for vector search.
    /// </summary>
    public static Activity? StartVectorSearchActivity(string indexName, int topK)
    {
        var activity = ActivitySource.StartActivity("vector.search", ActivityKind.Client);
        activity?.SetTag("index", indexName);
        activity?.SetTag("top_k", topK);
        return activity;
    }

    /// <summary>
    /// Starts a new activity for LLM generation.
    /// </summary>
    public static Activity? StartLlmGenerationActivity(string model, int contextTokens)
    {
        var activity = ActivitySource.StartActivity("llm.generate", ActivityKind.Client);
        activity?.SetTag("model", model);
        activity?.SetTag("context_tokens", contextTokens);
        return activity;
    }
}
