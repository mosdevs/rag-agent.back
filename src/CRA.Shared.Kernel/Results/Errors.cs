using FluentResults;

namespace CRA.Shared.Kernel.Results;

/// <summary>
/// Predefined error types for common failure scenarios.
/// </summary>
public static class Errors
{
    /// <summary>
    /// Creates a not found error.
    /// </summary>
    public static Error NotFound(string resource, object? id = null)
    {
        var message = id is not null
            ? $"{resource} with id '{id}' was not found."
            : $"{resource} was not found.";
        return new Error(message).WithMetadata("ErrorCode", "NOT_FOUND");
    }

    /// <summary>
    /// Creates a validation error.
    /// </summary>
    public static Error Validation(string propertyName, string message)
    {
        return new Error(message)
            .WithMetadata("ErrorCode", "VALIDATION_ERROR")
            .WithMetadata("PropertyName", propertyName);
    }

    /// <summary>
    /// Creates an unauthorized error.
    /// </summary>
    public static Error Unauthorized(string? message = null)
    {
        return new Error(message ?? "Unauthorized access.")
            .WithMetadata("ErrorCode", "UNAUTHORIZED");
    }

    /// <summary>
    /// Creates a forbidden error.
    /// </summary>
    public static Error Forbidden(string? message = null)
    {
        return new Error(message ?? "Access to this resource is forbidden.")
            .WithMetadata("ErrorCode", "FORBIDDEN");
    }

    /// <summary>
    /// Creates a conflict error.
    /// </summary>
    public static Error Conflict(string message)
    {
        return new Error(message)
            .WithMetadata("ErrorCode", "CONFLICT");
    }

    /// <summary>
    /// Creates an internal server error.
    /// </summary>
    public static Error Internal(string message, Exception? exception = null)
    {
        var error = new Error(message)
            .WithMetadata("ErrorCode", "INTERNAL_ERROR");
        if (exception is not null)
        {
            error = error.WithMetadata("Exception", exception.ToString());
        }
        return error;
    }

    /// <summary>
    /// Creates a rate limit exceeded error.
    /// </summary>
    public static Error RateLimited(string message, TimeSpan? retryAfter = null)
    {
        var error = new Error(message)
            .WithMetadata("ErrorCode", "RATE_LIMITED");
        if (retryAfter.HasValue)
        {
            error = error.WithMetadata("RetryAfterSeconds", (int)retryAfter.Value.TotalSeconds);
        }
        return error;
    }

    /// <summary>
    /// Creates a bad request error.
    /// </summary>
    public static Error BadRequest(string message)
    {
        return new Error(message)
            .WithMetadata("ErrorCode", "BAD_REQUEST");
    }

    /// <summary>
    /// Creates a concurrency error.
    /// </summary>
    public static Error Concurrency(string message)
    {
        return new Error(message)
            .WithMetadata("ErrorCode", "CONCURRENCY_CONFLICT");
    }
}
