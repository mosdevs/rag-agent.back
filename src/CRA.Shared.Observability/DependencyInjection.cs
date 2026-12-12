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
        // Add OpenTelemetry logging
        services.AddLogging(loggingBuilder =>
        {
            loggingBuilder.AddOpenTelemetry(options =>
            {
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
                    .AddMeter(CustomMetrics.MeterName)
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
        // Add Redis distributed caching with Aspire
        services.AddStackExchangeRedisCache(options =>
        {
            var connectionString = configuration.GetConnectionString("redis")
                ?? configuration["Redis:ConnectionString"]
                ?? "localhost:6379";
            options.Configuration = connectionString;
            options.InstanceName = "CRA";
        });

        services.AddSingleton(_ => new RabbitMqHealthCheckConnection(
            configuration.GetConnectionString("rabbitmq") ?? "amqp://cra:cra_dev@localhost:5672"));

        // Add health checks
        services.AddHealthChecks()
            .AddNpgSql(configuration.GetConnectionString("postgres") ?? "Host=localhost;Database=cra_chatbot;Username=cra;Password=cra_dev")
            .AddMongoDb(configuration.GetConnectionString("mongodb") ?? "mongodb://cra:cra_dev@localhost:27017")
            .AddRabbitMQ(serviceProvider => serviceProvider.GetRequiredService<RabbitMqHealthCheckConnection>().GetConnectionAsync())
            .AddRedis(configuration.GetConnectionString("redis") ?? "localhost:6379");

        return services;
    }

    private sealed class RabbitMqHealthCheckConnection(string connectionString) : IAsyncDisposable
    {
        private readonly ConnectionFactory _factory = new() { Uri = new Uri(connectionString) };
        private readonly SemaphoreSlim _connectionLock = new(1, 1);
        private IConnection? _connection;

        public async Task<IConnection> GetConnectionAsync()
        {
            await _connectionLock.WaitAsync().ConfigureAwait(false);
            try
            {
                _connection ??= await _factory.CreateConnectionAsync().ConfigureAwait(false);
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
