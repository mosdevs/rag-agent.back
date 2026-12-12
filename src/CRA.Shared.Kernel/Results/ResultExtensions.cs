using FluentResults;

namespace CRA.Shared.Kernel.Results;

/// <summary>
/// Extension methods for working with FluentResults.
/// </summary>
public static class ResultExtensions
{
    /// <summary>
    /// Creates a successful result with the specified value.
    /// </summary>
    public static Result<T> Ok<T>(T value)
    {
        return Result.Ok(value);
    }

    /// <summary>
    /// Creates a failed result with the specified error message.
    /// </summary>
    public static Result Fail(string errorMessage)
    {
        return Result.Fail(errorMessage);
    }

    /// <summary>
    /// Creates a failed result with the specified error.
    /// </summary>
    public static Result Fail(Error error)
    {
        return Result.Fail(error);
    }

    /// <summary>
    /// Creates a failed result with the specified errors.
    /// </summary>
    public static Result Fail(IEnumerable<Error> errors)
    {
        return Result.Fail(errors);
    }

    /// <summary>
    /// Creates a failed result with the specified error message.
    /// </summary>
    public static Result<T> Fail<T>(string errorMessage)
    {
        return Result.Fail<T>(errorMessage);
    }

    /// <summary>
    /// Creates a failed result with the specified error.
    /// </summary>
    public static Result<T> Fail<T>(Error error)
    {
        return Result.Fail<T>(error);
    }

    /// <summary>
    /// Creates a failed result with the specified errors.
    /// </summary>
    public static Result<T> Fail<T>(IEnumerable<Error> errors)
    {
        return Result.Fail<T>(errors);
    }

    /// <summary>
    /// Ensures the result is successful, otherwise throws an exception.
    /// </summary>
    public static T EnsureSuccess<T>(this Result<T> result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsFailed)
        {
            throw new InvalidOperationException($"Operation failed: {string.Join(", ", result.Errors.Select(e => e.Message))}");
        }
        return result.Value;
    }

    /// <summary>
    /// Ensures the result is successful, otherwise throws an exception.
    /// </summary>
    public static void EnsureSuccess(this Result result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsFailed)
        {
            throw new InvalidOperationException($"Operation failed: {string.Join(", ", result.Errors.Select(e => e.Message))}");
        }
    }
}
