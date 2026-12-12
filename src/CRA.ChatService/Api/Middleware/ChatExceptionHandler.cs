using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace CRA.ChatService.Api.Middleware;

internal sealed partial class ChatExceptionHandler(ILogger<ChatExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var status = exception is ValidationException ? 400 : 500;
        if (status == 500 && logger.IsEnabled(LogLevel.Error))
        {
            var exceptionType = exception.GetType().Name;
            LogFailure(logger, exceptionType, context.TraceIdentifier);
        }
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = status,
            Title = status == 400 ? "Invalid request" : "Unable to complete the request",
            Extensions = { ["traceId"] = context.TraceIdentifier }
        }, options: null, contentType: "application/problem+json", cancellationToken: cancellationToken).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Chat request failed with {ExceptionType}; trace {TraceId}")]
    private static partial void LogFailure(ILogger logger, string exceptionType, string traceId);
}
