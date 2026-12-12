using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using CRA.Shared.Messaging.Configuration;

namespace CRA.Shared.Messaging.Configuration;

/// <summary>
/// MassTransit configuration for RabbitMQ.
/// </summary>
public static class MassTransitConfiguration
{
    /// <summary>
    /// Configures MassTransit with RabbitMQ.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureConsumers">Optional action to configure consumers.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddMassTransitWithRabbitMq(
        this IServiceCollection services,
        Action<IBusRegistrationConfigurator>? configureConsumers = null)
    {
        services.AddMassTransit(x =>
        {
            configureConsumers?.Invoke(x);

            x.UsingRabbitMq((context, cfg) =>
            {
                var options = context.GetRequiredService<IOptions<RabbitMqOptions>>().Value;

                cfg.Host(options.Host, options.VirtualHost, h =>
                {
                    h.Username(options.Username);
                    h.Password(options.Password);
                    h.PublisherConfirmation = options.PublisherConfirms;
                });

                cfg.ConfigureEndpoints(context);

                // Configure exchange
                cfg.MessageTopology.SetEntityNameFormatter(new RabbitMqEntityNameFormatter(options.ExchangeName));

                // Retry policy
                cfg.UseMessageRetry(r =>
                {
                    var intervals = Enumerable.Range(0, options.Retry.MaxRetries)
                        .Select(attempt => TimeSpan.FromSeconds(Math.Min(
                            options.Retry.MaxIntervalSeconds,
                            options.Retry.InitialIntervalSeconds * Math.Pow(options.Retry.BackoffMultiplier, attempt))))
                        .ToArray();
                    r.Intervals(intervals);
                });
            });
        });

        return services;
    }
}

/// <summary>
/// Custom entity name formatter for RabbitMQ to use the configured exchange name.
/// </summary>
public sealed class RabbitMqEntityNameFormatter : IEntityNameFormatter
{
    private readonly string _exchangeName;

    public RabbitMqEntityNameFormatter(string exchangeName)
    {
        _exchangeName = exchangeName;
    }

    public string FormatEntityName<T>() => _exchangeName;

    public string FormatEntityName(Type entityType) => _exchangeName;

    public string FormatExchangeName<T>() => _exchangeName;

    public string FormatExchangeName(Type entityType) => _exchangeName;

    public static string FormatQueueName<T>(string? prefix = null) => FormatQueueName(typeof(T), prefix);

    public static string FormatQueueName(Type entityType, string? prefix = null)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        var name = entityType.Name;
        var kebabCase = string.Concat(name.Select((c, i) =>
            i > 0 && char.IsUpper(c) ? "-" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
        return prefix is not null ? $"{prefix}-{kebabCase}" : kebabCase;
    }

    public static string FormatRoutingKey<T>(string? suffix = null) => FormatRoutingKey(typeof(T), suffix);

    public static string FormatRoutingKey(Type entityType, string? suffix = null)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        var name = entityType.Name;
        var routingKey = string.Concat(name.Select((c, i) =>
            i > 0 && char.IsUpper(c) ? "." + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
        return suffix is not null ? $"{routingKey}.{suffix}" : routingKey;
    }
}
