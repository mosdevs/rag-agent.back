using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using FluentResults;
using MediatR;
using Microsoft.Extensions.Logging;
using CRA.Shared.Kernel.Cqrs;

namespace CRA.Shared.Kernel.Behaviors;

/// <summary>
/// MediatR pipeline behavior for logging request handling.
/// </summary>
/// <typeparam name="TRequest">The type of the request.</typeparam>
/// <typeparam name="TResponse">The type of the response.</typeparam>
public sealed class LoggingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private readonly ILogger<LoggingBehavior<TRequest, TResponse>> _logger;

    private static readonly Action<ILogger, string, object?, Exception?> LogHandling =
        LoggerMessage.Define<string, object?>(
            LogLevel.Information,
            new EventId(1, "HandlingRequest"),
            "Handling {RequestName} {@Request}");

    private static readonly Action<ILogger, string, long, Exception?> LogHandledSuccess =
        LoggerMessage.Define<string, long>(
            LogLevel.Information,
            new EventId(2, "HandledRequestSuccess"),
            "Handled {RequestName} in {ElapsedMs}ms");

    private static readonly Action<ILogger, string, long, string?, Exception?> LogHandledFailure =
        LoggerMessage.Define<string, long, string?>(
            LogLevel.Warning,
            new EventId(3, "HandledRequestFailure"),
            "Handled {RequestName} in {ElapsedMs}ms - Failed: {Error}");

    private static readonly Action<ILogger, string, long, Exception?> LogHandledError =
        LoggerMessage.Define<string, long>(
            LogLevel.Error,
            new EventId(4, "HandledRequestError"),
            "Error handling {RequestName} after {ElapsedMs}ms");

    /// <summary>
    /// Initializes a new instance of the <see cref="LoggingBehavior{TRequest, TResponse}"/> class.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    public LoggingBehavior(ILogger<LoggingBehavior<TRequest, TResponse>> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(next);
        var requestName = typeof(TRequest).Name;
        var stopwatch = Stopwatch.StartNew();

        LogHandling(_logger, requestName, request, null);

        try
        {
            var response = await next().ConfigureAwait(false);
            stopwatch.Stop();

            var isSuccess = true;
            string? errorMessage = null;

            if (response is Result result)
            {
                isSuccess = result.IsSuccess;
                if (!isSuccess)
                {
                    errorMessage = string.Join(", ", result.Errors.Select(e => e.Message));
                }
            }
            else if (typeof(TResponse).IsGenericType && typeof(TResponse).GetGenericTypeDefinition() == typeof(Result<>))
            {
                var isFailedProperty = typeof(TResponse).GetProperty("IsFailed");
                if (isFailedProperty is not null)
                {
                    isSuccess = !(bool)isFailedProperty.GetValue(response)!;
                    if (!isSuccess)
                    {
                        var errorsProperty = typeof(TResponse).GetProperty("Errors");
                        errorMessage = string.Join(", ", ((System.Collections.IEnumerable?)errorsProperty?.GetValue(response))?.Cast<FluentResults.Error>().Select(e => e.Message) ?? []);
                    }
                }
            }

            if (isSuccess)
            {
                LogHandledSuccess(_logger, requestName, stopwatch.ElapsedMilliseconds, null);
            }
            else
            {
                LogHandledFailure(_logger, requestName, stopwatch.ElapsedMilliseconds, errorMessage, null);
            }

            return response;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            LogHandledError(_logger, requestName, stopwatch.ElapsedMilliseconds, ex);
            throw;
        }
    }
}
