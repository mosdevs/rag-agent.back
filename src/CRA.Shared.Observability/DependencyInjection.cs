using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using CRA.Shared.Observability.Metrics;
using CRA.Shared.Observability.Tracing;
using RabbitMQ.Client;

namespace CRA.Shared.Observability;

/// <summary>
/// Extension methods for registering Shared.Observability services.
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// Adds Shared.Observability services to the DI container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration.</param>
    /// <param name="serviceName">The name of the service.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSharedObservability(
        this IServiceCollection services,
        IConfiguration configuration,
        string serviceName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        // Add OpenTelemetry logging
        services.AddLogging(loggingBuilder =>
        {
            // Native transport errors can include remote bodies and message payloads.
            // Service outbox workers emit sanitized operational failures instead.
            loggingBuilder.AddFilter("MassTransit", LogLevel.None);
            loggingBuilder.Configure(options => options.ActivityTrackingOptions =
                ActivityTrackingOptions.TraceId | ActivityTrackingOptions.SpanId | ActivityTrackingOptions.ParentId);
            loggingBuilder.AddJsonConsole(options =>
            {
                options.IncludeScopes = true;
                options.UseUtcTimestamp = true;
                options.TimestampFormat = "O";
            });
            loggingBuilder.AddOpenTelemetry(options =>
            {
                options.IncludeScopes = true;
                options.SetResourceBuilder(OpenTelemetry.Resources.ResourceBuilder.CreateDefault()
                    .AddService(serviceName))
                    .AddOtlpExporter();
            });
        });

        // Add OpenTelemetry metrics
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName)
                .AddAttributes(new Dictionary<string, object>
                {
                    ["service.namespace"] = "CRA",
                    ["deployment.environment"] = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development"
                }))
            .WithMetrics(metrics =>
            {
                metrics
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    .AddProcessInstrumentation()
                    .AddMeter(CustomMetrics.MeterName, "MassTransit", "Microsoft.AspNetCore.Http.Connections")
                    .AddView("http.server.request.duration", new ExplicitBucketHistogramConfiguration
                    {
                        Boundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60]
                    })
                    .AddView("cra_rag_pipeline_duration_seconds", new ExplicitBucketHistogramConfiguration
                    {
                        Boundaries = [0.1, 0.5, 1, 2.5, 5, 10, 30, 60, 120]
                    })
                    .AddOtlpExporter();
            })
            .WithTracing(tracing =>
            {
                tracing.ConfigureTracing(serviceName);
            });

        // Add Aspire integrations for observability
        services.AddServiceDefaults(configuration);

        return services;
    }

    /// <summary>
    /// Adds Aspire service defaults for the service.
    /// </summary>
    private static IServiceCollection AddServiceDefaults(this IServiceCollection services, IConfiguration configuration)
    {
        // Services own their data stores. Only explicit shared dependencies belong in readiness.
        var redis = configuration.GetConnectionString("redis") ?? configuration["Redis:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(redis))
        {
            services.AddStackExchangeRedisCache(options =>
            {
                options.Configuration = redis;
                options.InstanceName = "CRA";
            });
            services.AddHealthChecks().AddRedis(redis, name: "redis", tags: ["ready"], timeout: TimeSpan.FromSeconds(3));
        }
        var rabbit = configuration.GetConnectionString("rabbitmq");
        if (!string.IsNullOrWhiteSpace(rabbit))
        {
            services.AddSingleton(_ => new RabbitMqHealthCheckConnection(rabbit));
            services.AddHealthChecks().AddRabbitMQ(
                serviceProvider => serviceProvider.GetRequiredService<RabbitMqHealthCheckConnection>().GetConnectionAsync(),
                name: "rabbitmq", tags: ["ready"], timeout: TimeSpan.FromSeconds(3));
        }

        return services;
    }

    private sealed class RabbitMqHealthCheckConnection(string connectionString) : IAsyncDisposable
    {
        private readonly ConnectionFactory _factory = new()
        {
            Uri = new Uri(connectionString),
            RequestedConnectionTimeout = TimeSpan.FromSeconds(3),
            HandshakeContinuationTimeout = TimeSpan.FromSeconds(3)
        };
        private readonly SemaphoreSlim _connectionLock = new(1, 1);
        private IConnection? _connection;

        public async Task<IConnection> GetConnectionAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _connectionLock.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                if (_connection is not null && !_connection.IsOpen)
                {
                    await _connection.DisposeAsync().ConfigureAwait(false);
                    _connection = null;
                }
                _connection ??= await _factory.CreateConnectionAsync(deadline.Token).ConfigureAwait(false);
                return _connection;
            }
            finally
            {
                _connectionLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _connectionLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_connection is not null)
                {
                    await _connection.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _connectionLock.Release();
                _connectionLock.Dispose();
            }
        }
    }
}
