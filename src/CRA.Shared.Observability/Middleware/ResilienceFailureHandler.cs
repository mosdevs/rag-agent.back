using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace CRA.Shared.Observability.Middleware;

internal sealed class ResilienceFailureHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is BrokenCircuitException or TimeoutRejectedException or RateLimiterRejectedException)
        {
            throw new HttpRequestException("The upstream service is temporarily unavailable.", exception);
        }
    }
}
