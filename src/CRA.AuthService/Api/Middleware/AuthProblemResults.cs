using FluentResults;
using Microsoft.AspNetCore.Mvc;

namespace CRA.AuthService.Api.Middleware;

internal static class AuthProblemResults
{
    internal static ObjectResult FromFailure(ControllerBase controller, IReadOnlyList<IError> errors)
    {
        var errorCode = errors.Select(error => error.Metadata.GetValueOrDefault("ErrorCode") as string).FirstOrDefault();
        var (status, title) = errorCode switch
        {
            "UNAUTHORIZED" => (StatusCodes.Status401Unauthorized, "Invalid credentials"),
            "FORBIDDEN" => (StatusCodes.Status403Forbidden, "Access denied"),
            "NOT_FOUND" => (StatusCodes.Status404NotFound, "Profile not found"),
            "CONFLICT" or "CONCURRENCY_CONFLICT" => (StatusCodes.Status409Conflict, "Conflicting request"),
            "RATE_LIMITED" => (StatusCodes.Status429TooManyRequests, "Too many requests"),
            "SERVICE_UNAVAILABLE" => (StatusCodes.Status503ServiceUnavailable, "Service temporarily unavailable"),
            "VALIDATION_ERROR" or "BAD_REQUEST" => (StatusCodes.Status400BadRequest, "Invalid request"),
            _ => (StatusCodes.Status500InternalServerError, "Unable to complete the request")
        };

        if (status == StatusCodes.Status429TooManyRequests)
        {
            var retryAfter = errors.Select(error => error.Metadata.GetValueOrDefault("RetryAfterSeconds")).OfType<int>().FirstOrDefault();
            controller.Response.Headers.RetryAfter = Math.Max(1, retryAfter).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // MVC's ProblemDetailsFactory already supplies traceId; adding it again throws on expected failures.
        return controller.Problem(statusCode: status, title: title);
    }
}
