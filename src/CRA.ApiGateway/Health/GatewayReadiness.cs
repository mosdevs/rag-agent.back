using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yarp.ReverseProxy.Configuration;

namespace CRA.ApiGateway.Health;

public sealed class GatewayReadiness(IProxyConfigProvider proxyConfig, IHttpClientFactory clients) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var clusters = proxyConfig.GetConfig().Clusters;
        if (clusters.Count == 0) return HealthCheckResult.Unhealthy("No downstream services configured.");
        var results = await Task.WhenAll(clusters.Select(async cluster =>
        {
            if (cluster.Destinations is null || cluster.Destinations.Count == 0) return false;
            var destinations = await Task.WhenAll(cluster.Destinations.Values.Select(destination =>
                IsReadyAsync(destination.Address, cancellationToken))).ConfigureAwait(false);
            return destinations.Any(ready => ready);
        })).ConfigureAwait(false);
        return results.All(ready => ready) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("A downstream service is unavailable.");
    }

    private async Task<bool> IsReadyAsync(string address, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await clients.CreateClient("gateway-health")
                .GetAsync(new Uri(new Uri(address), "ready"), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }
}
