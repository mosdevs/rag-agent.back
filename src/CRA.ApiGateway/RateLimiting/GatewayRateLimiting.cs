using System.Globalization;
using System.Threading.RateLimiting;
using CRA.ApiGateway.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Model;

namespace CRA.ApiGateway.RateLimiting;

internal static class GatewayRateLimiting
{
    internal static IServiceCollection AddGatewayRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("api", context => Partition(context, anonymous: false));
            options.AddPolicy("anonymous", context => Partition(context, anonymous: true));
            options.OnRejected = async (context, cancellationToken) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    context.HttpContext.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                await context.HttpContext.Response.WriteAsJsonAsync(new ProblemDetails
                {
                    Status = StatusCodes.Status429TooManyRequests,
                    Title = "Too many requests",
                    Extensions = { ["traceId"] = context.HttpContext.TraceIdentifier }
                }, options: null, contentType: "application/problem+json", cancellationToken: cancellationToken).ConfigureAwait(false);
            };
        });
        return services;
    }

    private static RateLimitPartition<string> Partition(HttpContext context, bool anonymous)
    {
        var limits = context.RequestServices.GetRequiredService<IOptions<GatewayOptions>>().Value.RateLimiting;
        var route = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config.RouteId ?? "unknown";
        var peer = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var caller = anonymous ? peer : context.User.FindFirst("sub")?.Value ?? peer;
        return RateLimitPartition.GetFixedWindowLimiter($"{route}:{caller}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = anonymous ? limits.AnonymousPermitLimit : limits.PermitLimit,
            Window = TimeSpan.FromSeconds(limits.WindowSeconds),
            AutoReplenishment = true,
            QueueLimit = 0
        });
    }
}
