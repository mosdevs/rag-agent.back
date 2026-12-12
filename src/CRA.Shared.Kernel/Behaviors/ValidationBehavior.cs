using System.Threading;
using System.Threading.Tasks;
using FluentValidation;
using FluentResults;
using MediatR;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;

namespace CRA.Shared.Kernel.Behaviors;

/// <summary>
/// MediatR pipeline behavior for validating requests using FluentValidation.
/// </summary>
/// <typeparam name="TRequest">The type of the request.</typeparam>
/// <typeparam name="TResponse">The type of the response.</typeparam>
public sealed class ValidationBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private readonly IEnumerable<IValidator<TRequest>> _validators;

    /// <summary>
    /// Initializes a new instance of the <see cref="ValidationBehavior{TRequest, TResponse}"/> class.
    /// </summary>
    /// <param name="validators">The validators for the request type.</param>
    public ValidationBehavior(IEnumerable<IValidator<TRequest>> validators)
    {
        _validators = validators;
    }

    /// <inheritdoc />
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (!_validators.Any())
        {
            return await next().ConfigureAwait(false);
        }

        var context = new ValidationContext<TRequest>(request);
        var validationResults = await Task.WhenAll(
            _validators.Select(v => v.ValidateAsync(context, cancellationToken))).ConfigureAwait(false);

        var validationFailures = validationResults
            .SelectMany(r => r.Errors)
            .Where(f => f is not null)
            .ToList();

        if (validationFailures.Count != 0)
        {
            var errors = validationFailures.Select(f => Errors.Validation(f.PropertyName, f.ErrorMessage));
            return CreateFailedResponse(errors);
        }

        return await next().ConfigureAwait(false);
    }

    private static TResponse CreateFailedResponse(IEnumerable<Error> errors)
    {
        // Handle Result<T> response type
        var responseType = typeof(TResponse);
        if (responseType.IsGenericType && responseType.GetGenericTypeDefinition() == typeof(Result<>))
        {
            var valueType = responseType.GetGenericArguments()[0];
            var failMethod = typeof(ResultExtensions).GetMethods()
                .Single(method => method.Name == nameof(ResultExtensions.Fail) && method.IsGenericMethodDefinition
                    && method.GetParameters() is [{ ParameterType: var parameterType }]
                    && parameterType == typeof(IEnumerable<Error>))
                .MakeGenericMethod(valueType);
            return (TResponse)failMethod.Invoke(null, [errors])!;
        }

        // Handle non-generic Result response type
        if (responseType == typeof(Result))
        {
            return (TResponse)(object)Result.Fail(errors);
        }

        // For other response types, throw validation exception
        var failures = new List<FluentValidation.Results.ValidationFailure>
        {
            new("Validation failed", "Validation failed")
        };
        throw new ValidationException(failures);
    }
}
