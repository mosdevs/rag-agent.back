using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace CRA.Shared.Observability.Middleware;

/// <summary>Bounds caller supplied correlation identifiers and uses them consistently.</summary>
internal sealed partial class CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
{
    internal const string HeaderName = "X-Correlation-ID";

    public async Task InvokeAsync(HttpContext context)
    {
        var values = context.Request.Headers[HeaderName];
        var supplied = values.Count == 1 ? values[0] : null;
        var correlation = IsValid(supplied) ? supplied! : Guid.NewGuid().ToString("N");
        context.TraceIdentifier = correlation;
        context.Request.Headers[HeaderName] = correlation;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlation;
            return Task.CompletedTask;
        });
        Activity.Current?.SetTag("correlation.id", correlation);
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlation });
        var started = Stopwatch.GetTimestamp();
        try { await next(context).ConfigureAwait(false); }
        finally
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                LogRequest(logger, context.Request.Method, context.Response.StatusCode, elapsed);
            }
        }
    }

    internal static bool IsValid(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    [LoggerMessage(Level = LogLevel.Information, Message = "HTTP {Method} completed with {StatusCode} in {ElapsedMs}ms")]
    private static partial void LogRequest(ILogger logger, string method, int statusCode, double elapsedMs);
}
