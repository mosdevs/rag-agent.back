using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace CRA.Shared.Observability.Logging;

/// <summary>
/// Extension methods for structured logging with correlation IDs.
/// </summary>
public static class StructuredLogging
{
    private static readonly Action<ILogger, string, object?, Exception?> LogOperationStartedMessage =
        LoggerMessage.Define<string, object?>(
            LogLevel.Information,
            new EventId(1, nameof(LogOperationStart)),
            "Starting operation {OperationName} {@AdditionalData}");

    private static readonly Action<ILogger, string, double, object?, Exception?> LogOperationCompletedMessage =
        LoggerMessage.Define<string, double, object?>(
            LogLevel.Information,
            new EventId(2, nameof(LogOperationComplete)),
            "Completed operation {OperationName} in {ElapsedMs}ms {@Result}");

    private static readonly Action<ILogger, string, double, object?, Exception?> LogOperationFailedMessage =
        LoggerMessage.Define<string, double, object?>(
            LogLevel.Error,
            new EventId(3, nameof(LogOperationFailed)),
            "Failed operation {OperationName} after {ElapsedMs}ms {@AdditionalData}");

    /// <summary>
    /// Begins a scoped operation with correlation ID tracking.
    /// </summary>
    /// <typeparam name="T">The type of the logger category.</typeparam>
    /// <param name="logger">The logger.</param>
    /// <param name="operationName">The name of the operation.</param>
    /// <param name="correlationId">Optional correlation ID.</param>
    /// <returns>A scope that tracks the operation.</returns>
    public static IDisposable? BeginOperationScope<T>(
        this ILogger<T> logger,
        string operationName,
        Guid? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(logger);

        var corrId = correlationId?.ToString() ?? Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString();
        return logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = corrId,
            ["OperationName"] = operationName
        });
    }

    /// <summary>
    /// Logs the start of an operation.
    /// </summary>
    public static void LogOperationStart<T>(
        this ILogger<T> logger,
        string operationName,
        object? additionalData = null)
    {
        ArgumentNullException.ThrowIfNull(logger);

        LogOperationStartedMessage(logger, operationName, additionalData, null);
    }

    /// <summary>
    /// Logs the completion of an operation.
    /// </summary>
    public static void LogOperationComplete<T>(
        this ILogger<T> logger,
        string operationName,
        TimeSpan elapsed,
        object? result = null)
    {
        ArgumentNullException.ThrowIfNull(logger);

        if (logger.IsEnabled(LogLevel.Information))
        {
            LogOperationCompletedMessage(logger, operationName, elapsed.TotalMilliseconds, result, null);
        }
    }

    /// <summary>
    /// Logs an operation failure.
    /// </summary>
    public static void LogOperationFailed<T>(
        this ILogger<T> logger,
        string operationName,
        TimeSpan elapsed,
        Exception exception,
        object? additionalData = null)
    {
        ArgumentNullException.ThrowIfNull(logger);

        if (logger.IsEnabled(LogLevel.Error))
        {
            LogOperationFailedMessage(logger, operationName, elapsed.TotalMilliseconds, additionalData, exception);
        }
    }
}
