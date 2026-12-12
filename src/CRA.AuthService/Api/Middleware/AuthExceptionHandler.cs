using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace CRA.AuthService.Api.Middleware;

internal sealed partial class AuthExceptionHandler(ILogger<AuthExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(exception);
        // Exception messages can contain provider responses or database values. Log only type and trace identity.
        if (logger.IsEnabled(LogLevel.Error))
        {
            var exceptionType = exception.GetType().Name;
            LogFailure(logger, exceptionType, httpContext.TraceIdentifier);
        }
        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await httpContext.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = StatusCodes.Status500InternalServerError,
            Title = "Unable to complete the request",
            Extensions = { ["traceId"] = httpContext.TraceIdentifier }
        }, options: null, contentType: "application/problem+json", cancellationToken: cancellationToken).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Auth request failed with {ExceptionType}; trace {TraceId}")]
    private static partial void LogFailure(ILogger logger, string exceptionType, string traceId);
}
