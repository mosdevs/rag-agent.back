using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using CRA.Shared.Kernel.Messaging;
using CRA.Shared.Messaging.Configuration;

namespace CRA.Shared.Messaging;

/// <summary>
/// Extension methods for registering Shared.Messaging services.
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// Adds Shared.Messaging services to the DI container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration.</param>
    /// <param name="configureConsumers">Optional action to configure consumers.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSharedMessaging(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<IBusRegistrationConfigurator>? configureConsumers = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Bind RabbitMQ options
        services.Configure<RabbitMqOptions>(configuration.GetSection(RabbitMqOptions.SectionName));

        // Add MassTransit with RabbitMQ
        services.AddMassTransitWithRabbitMq(configureConsumers);

        // Register message publisher
        services.AddScoped<IMessagePublisher, RabbitMqMessagePublisher>();

        return services;
    }
}
