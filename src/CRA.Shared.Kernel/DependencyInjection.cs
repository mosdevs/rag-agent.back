using System.Reflection;
using FluentValidation;
using FluentResults;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using CRA.Shared.Kernel.Behaviors;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Domain;
using CRA.Shared.Kernel.Messaging;

namespace CRA.Shared.Kernel;

/// <summary>
/// Extension methods for registering Shared.Kernel services.
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// Adds Shared.Kernel services to the DI container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assemblies">Assemblies to scan for handlers and validators.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSharedKernel(
        this IServiceCollection services,
        params Assembly[] assemblies)
    {
        // Register MediatR
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblies(assemblies));

        // Register FluentValidation
        services.AddValidatorsFromAssemblies(assemblies);

        // Register pipeline behaviors (order matters - outer to inner)
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(LoggingBehavior<,>));
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(DomainEventPublishingBehavior<,>));

        // Register domain event publisher (implementation in Shared.Messaging)
        services.AddScoped<IDomainEventPublisher, DomainEventPublisherAdapter>();

        // Register message publisher (implementation in Shared.Messaging)
        services.AddScoped<IMessagePublisher, MessagePublisherAdapter>();

        return services;
    }

    /// <summary>
    /// Adds EF Core transaction behavior for the specified DbContext.
    /// </summary>
    /// <typeparam name="TDbContext">The DbContext type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddTransactionalBehavior<TDbContext>(this IServiceCollection services)
        where TDbContext : Microsoft.EntityFrameworkCore.DbContext
    {
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(TransactionBehavior<,,>).MakeGenericType(typeof(ICommand), typeof(Result), typeof(TDbContext)));
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(TransactionBehavior<,,>).MakeGenericType(typeof(ICommand<>), typeof(Result<>), typeof(TDbContext)));

        return services;
    }

    // Adapters to avoid circular dependency - actual implementations in Shared.Messaging
    private sealed class DomainEventPublisherAdapter : IDomainEventPublisher
    {
        private readonly IMessagePublisher _messagePublisher;

        public DomainEventPublisherAdapter(IMessagePublisher messagePublisher)
        {
            _messagePublisher = messagePublisher;
        }

        public async Task PublishAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default)
        {
            await _messagePublisher.PublishAsync(domainEvent, cancellationToken).ConfigureAwait(false);
        }

        public async Task PublishAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default)
        {
            foreach (var domainEvent in domainEvents)
            {
                await _messagePublisher.PublishAsync(domainEvent, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class MessagePublisherAdapter : IMessagePublisher
    {
        // This will be replaced by the actual implementation from Shared.Messaging
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : class
        {
            return Task.CompletedTask;
        }

        public Task PublishAsync<TEvent>(TEvent @event, string routingKey, CancellationToken cancellationToken = default)
            where TEvent : class
        {
            return Task.CompletedTask;
        }
    }
}
