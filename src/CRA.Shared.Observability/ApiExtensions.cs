using System.Net;
using CRA.Shared.Observability.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace CRA.Shared.Observability;

/// <summary>Common HTTP transport behavior without domain or persistence dependencies.</summary>
public static class ApiExtensions
{
    /// <summary>Registers sanitized problems and explicitly trusted proxy settings.</summary>
    public static IServiceCollection AddSharedApi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<ApiTransportOptions>().BindConfiguration("Api")
            .Validate(options => options.TrustedProxies.All(proxy => IPAddress.TryParse(proxy, out _)),
                "Api:TrustedProxies must contain only proxy IP addresses.").ValidateOnStart();
        services.AddOptions<ForwardedHeadersOptions>().Configure<IOptions<ApiTransportOptions>>((options, transport) =>
        {
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            options.ForwardLimit = 1;
            // No configured proxy means forwarded headers are ignored, including loopback callers.
            options.ForwardedHeaders = transport.Value.TrustedProxies.Length == 0
                ? ForwardedHeaders.None : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            foreach (var proxy in transport.Value.TrustedProxies)
                options.KnownProxies.Add(IPAddress.Parse(proxy));
        });
        services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
        {
            context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
            context.ProblemDetails.Extensions["correlationId"] = context.HttpContext.TraceIdentifier;
        });
        services.AddExceptionHandler<SanitizedExceptionHandler>();
        services.AddLogging(logging =>
        {
            // Framework URL logs may include query credentials or search content.
            logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
            logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
            // Polly telemetry includes caught provider exception messages. Our handler
            // reports only a sanitized failure type through the API failure contract.
            logging.AddFilter("Polly", LogLevel.None);
        });
        services.AddHttpContextAccessor();
        services.AddTransient<CorrelationIdHandler>();
        services.AddTransient<ResilienceFailureHandler>();
        services.ConfigureHttpClientDefaults(http =>
        {
            http.AddHttpMessageHandler<CorrelationIdHandler>();
            // Translate Polly faults back to the existing application HTTP failure contract.
            http.AddHttpMessageHandler<ResilienceFailureHandler>();
            http.AddStandardResilienceHandler(options =>
            {
                // The pinned DisableFor helper examines only response.RequestMessage,
                // so exception/timeout outcomes still retry unsafe requests. Read the
                // original request from Polly's context before handling any outcome.
                var transientFailure = options.Retry.ShouldHandle;
                options.Retry.ShouldHandle = async arguments =>
                {
                    var method = arguments.Context.GetRequestMessage()?.Method;
                    return (method == HttpMethod.Get || method == HttpMethod.Head) &&
                        await transientFailure(arguments).ConfigureAwait(false);
                };
                options.Retry.MaxRetryAttempts = 2;
                options.Retry.Delay = TimeSpan.FromMilliseconds(200);
                options.Retry.UseJitter = true;
                options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(30);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(60);
                options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
                options.CircuitBreaker.MinimumThroughput = 5;
                options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
                options.RateLimiter.DefaultRateLimiterOptions.PermitLimit = 32;
                options.RateLimiter.DefaultRateLimiterOptions.QueueLimit = 0;
            });
        });
        return services;
    }

    /// <summary>Applies transport middleware before authentication, routing, and proxying.</summary>
    public static IApplicationBuilder UseSharedApi(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseForwardedHeaders();
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseExceptionHandler(new ExceptionHandlerOptions { SuppressDiagnosticsCallback = _ => true });
        app.UseStatusCodePages(context =>
        {
            var http = context.HttpContext;
            return http.Response.WriteAsJsonAsync(new ProblemDetails
            {
                Status = http.Response.StatusCode,
                Title = ReasonPhrases.GetReasonPhrase(http.Response.StatusCode),
                Extensions = { ["traceId"] = http.TraceIdentifier, ["correlationId"] = http.TraceIdentifier }
            }, options: null, contentType: "application/problem+json", cancellationToken: http.RequestAborted);
        });
        return app;
    }
}

/// <summary>Explicit reverse proxy addresses trusted to assert the client address and scheme.</summary>
public sealed class ApiTransportOptions
{
    public string[] TrustedProxies { get; set; } = [];
}
