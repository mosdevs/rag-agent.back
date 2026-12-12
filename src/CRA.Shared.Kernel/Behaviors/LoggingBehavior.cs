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

    private static readonly Action<ILogger, string, Exception?> LogHandling =
        LoggerMessage.Define<string>(
            LogLevel.Information,
            new EventId(1, "HandlingRequest"),
            "Handling {RequestName}");

    private static readonly Action<ILogger, string, long, Exception?> LogHandledSuccess =
        LoggerMessage.Define<string, long>(
            LogLevel.Information,
            new EventId(2, "HandledRequestSuccess"),
            "Handled {RequestName} in {ElapsedMs}ms");

    private static readonly Action<ILogger, string, long, Exception?> LogHandledFailure =
        LoggerMessage.Define<string, long>(
            LogLevel.Warning,
            new EventId(3, "HandledRequestFailure"),
            "Handled {RequestName} in {ElapsedMs}ms - Failed");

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

        // Commands can contain credentials and profile data. Log operation metadata only.
        LogHandling(_logger, requestName, null);

        try
        {
            var response = await next().ConfigureAwait(false);
            stopwatch.Stop();

            var isSuccess = response is not IResultBase result || result.IsSuccess;

            if (isSuccess)
            {
                LogHandledSuccess(_logger, requestName, stopwatch.ElapsedMilliseconds, null);
            }
            else
            {
                LogHandledFailure(_logger, requestName, stopwatch.ElapsedMilliseconds, null);
            }

            return response;
        }
        catch (Exception)
        {
            stopwatch.Stop();
            LogHandledError(_logger, requestName, stopwatch.ElapsedMilliseconds, null);
            throw;
        }
    }
}
