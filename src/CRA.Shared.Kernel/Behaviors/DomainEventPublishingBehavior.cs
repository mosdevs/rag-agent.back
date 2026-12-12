using System.Threading;
using System.Threading.Tasks;
using FluentResults;
using MediatR;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Domain;

namespace CRA.Shared.Kernel.Behaviors;

/// <summary>
/// MediatR pipeline behavior for publishing domain events after successful command handling.
/// </summary>
/// <typeparam name="TRequest">The type of the request.</typeparam>
/// <typeparam name="TResponse">The type of the response.</typeparam>
public sealed class DomainEventPublishingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private readonly IDomainEventPublisher _domainEventPublisher;
    private readonly IServiceProvider _serviceProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="DomainEventPublishingBehavior{TRequest, TResponse}"/> class.
    /// </summary>
    /// <param name="domainEventPublisher">The domain event publisher.</param>
    /// <param name="serviceProvider">The service provider for resolving aggregates.</param>
    public DomainEventPublishingBehavior(
        IDomainEventPublisher domainEventPublisher,
        IServiceProvider serviceProvider)
    {
        _domainEventPublisher = domainEventPublisher;
        _serviceProvider = serviceProvider;
    }

    /// <inheritdoc />
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(next);
        var response = await next().ConfigureAwait(false);

        // Only publish domain events for commands (not queries) that resulted in success
        if (request is ICommand)
        {
            var isSuccess = true;

            if (response is Result result)
            {
                isSuccess = result.IsSuccess;
            }
            else if (typeof(TResponse).IsGenericType && typeof(TResponse).GetGenericTypeDefinition() == typeof(Result<>))
            {
                var isFailedProperty = typeof(TResponse).GetProperty("IsFailed");
                if (isFailedProperty is not null)
                {
                    isSuccess = !(bool)isFailedProperty.GetValue(response)!;
                }
            }

            if (isSuccess)
            {
                // Note: In a real implementation, you would collect domain events from aggregates
                // that were modified during command handling. This typically requires a unit of work
                // or tracking modified aggregates. For now, this behavior serves as the publishing point.
                // The actual event collection would be done in the infrastructure layer.
            }
        }

        return response;
    }
}
