using FluentResults;
using Microsoft.AspNetCore.Mvc;

namespace CRA.ChatService.Api.Middleware;

internal static class ChatProblemResults
{
    internal static ObjectResult FromFailure(ControllerBase controller, IReadOnlyList<IError> errors)
    {
        var code = errors.Select(error => error.Metadata.GetValueOrDefault("ErrorCode") as string).FirstOrDefault();
        var (status, title) = code switch
        {
            "UNAUTHORIZED" => (401, "Invalid credentials"),
            "FORBIDDEN" => (403, "Access denied"),
            "NOT_FOUND" => (404, "Session not found"),
            "CONFLICT" or "CONCURRENCY_CONFLICT" => (409, "Conflicting request"),
            "RATE_LIMITED" => (429, "Too many requests"),
            "SERVICE_UNAVAILABLE" => (503, "Service temporarily unavailable"),
            "VALIDATION_ERROR" or "BAD_REQUEST" => (400, "Invalid request"),
            _ => (500, "Unable to complete the request")
        };
        return controller.Problem(statusCode: status, title: title);
    }
}
