using System.Threading;
using System.Threading.Tasks;
using FluentResults;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using CRA.Shared.Kernel.Cqrs;

namespace CRA.Shared.Kernel.Behaviors;

/// <summary>
/// MediatR pipeline behavior for managing EF Core transactions.
/// Only applies to commands (not queries) and wraps the handler in a transaction.
/// </summary>
/// <typeparam name="TRequest">The type of the request.</typeparam>
/// <typeparam name="TResponse">The type of the response.</typeparam>
/// <typeparam name="TDbContext">The type of the DbContext.</typeparam>
public sealed class TransactionBehavior<TRequest, TResponse, TDbContext> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
    where TDbContext : DbContext
{
    private readonly IServiceProvider _serviceProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="TransactionBehavior{TRequest, TResponse, TDbContext}"/> class.
    /// </summary>
    /// <param name="serviceProvider">The service provider for resolving the DbContext.</param>
    public TransactionBehavior(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    /// <inheritdoc />
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(next);
        // Only use transactions for commands, not queries
        if (request is not ICommand)
        {
            return await next().ConfigureAwait(false);
        }

        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();

        // Check if there's already an active transaction
        if (dbContext.Database.CurrentTransaction is not null)
        {
            return await next().ConfigureAwait(false);
        }

        var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);

        try
        {
            var response = await next().ConfigureAwait(false);

            // Check if the response indicates success
            var isSuccess = true;
            if (response is Result result)
            {
                isSuccess = result.IsSuccess;
            }
            else if (response is Result<object> resultObj)
            {
                isSuccess = resultObj.IsSuccess;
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
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            return response;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }
}
