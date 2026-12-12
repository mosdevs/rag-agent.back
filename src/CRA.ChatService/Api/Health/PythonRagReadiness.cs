using CRA.ChatService.Infrastructure.Rag;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CRA.ChatService.Api.Health;

internal sealed class PythonRagReadiness(IServiceScopeFactory scopes, TimeProvider clock) : IHealthCheck, IDisposable
{
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private DateTimeOffset _validUntil;
    private HealthCheckResult _result = HealthCheckResult.Unhealthy("Python RAG prerequisites have not been checked.");

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (clock.GetUtcNow() < _validUntil) return _result;
            var scope = scopes.CreateAsyncScope();
            await using var lifetime = scope.ConfigureAwait(false);
            var client = scope.ServiceProvider.GetRequiredService<PythonRagClient>();
            var ready = await client.CheckAsync(cancellationToken).ConfigureAwait(false);
            _result = ready ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Python RAG runtime or indexes are unavailable.");
            _validUntil = clock.GetUtcNow().AddSeconds(ready ? 30 : 5);
            return _result;
        }
        finally
        {
            _refresh.Release();
        }
    }

    public void Dispose() => _refresh.Dispose();
}
