using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;

namespace CRA.AuthService.Api.RateLimiting;

internal static class AuthRateLimiting
{
    internal const string OtpSendPolicy = "otp-send";
    internal const string OtpVerifyPolicy = "otp-verify";
    internal const string RefreshPolicy = "refresh";

    internal static IServiceCollection AddAuthRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                RateLimitPartition.GetConcurrencyLimiter("auth", _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = 128,
                    QueueLimit = 0
                }));
            AddIpPolicy(OtpSendPolicy, 10);
            AddIpPolicy(OtpVerifyPolicy, 30);
            AddIpPolicy(RefreshPolicy, 60);
            options.OnRejected = async (context, cancellationToken) =>
            {
                var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry)
                    ? Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)) : 1;
                context.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await context.HttpContext.Response.WriteAsJsonAsync(new ProblemDetails
                {
                    Status = StatusCodes.Status429TooManyRequests,
                    Title = "Too many requests",
                    Extensions = { ["traceId"] = context.HttpContext.TraceIdentifier }
                }, options: null, contentType: "application/problem+json", cancellationToken: cancellationToken).ConfigureAwait(false);
            };

            void AddIpPolicy(string name, int permitLimit)
            {
                options.AddPolicy(name, context => RateLimitPartition.GetSlidingWindowLimiter(
                    GetIpBucket(context), _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = TimeSpan.FromMinutes(1),
                        SegmentsPerWindow = 6,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
            }
        });
        return services;
    }

    private static int GetIpBucket(HttpContext context)
    {
        // Bounded hash buckets prevent an unbounded limiter cache when source addresses are attacker-controlled.
        // Forwarded headers are deliberately not trusted; configure a known proxy before changing that boundary.
        var address = context.Connection.RemoteIpAddress?.MapToIPv6().GetAddressBytes() ?? [];
        return BitConverter.ToUInt16(SHA256.HashData(address)) % 1024;
    }
}
