using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace CRA.Shared.Observability.Middleware;

internal sealed partial class SanitizedExceptionHandler(ILogger<SanitizedExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var status = exception switch
        {
            ValidationException or InvalidDataException => StatusCodes.Status400BadRequest,
            BadHttpRequestException bad => bad.StatusCode,
            _ => StatusCodes.Status500InternalServerError
        };
        if (status >= 500 && logger.IsEnabled(LogLevel.Error))
        {
            var exceptionType = exception.GetType().Name;
            LogFailure(logger, exceptionType, context.TraceIdentifier);
        }
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = status,
            Title = status < 500 ? "Invalid request" : "Unable to complete the request",
            Extensions = { ["traceId"] = context.TraceIdentifier, ["correlationId"] = context.TraceIdentifier }
        }, options: null, contentType: "application/problem+json", cancellationToken: cancellationToken).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Request failed with {ExceptionType}; trace {TraceId}")]
    private static partial void LogFailure(ILogger logger, string exceptionType, string traceId);
}
