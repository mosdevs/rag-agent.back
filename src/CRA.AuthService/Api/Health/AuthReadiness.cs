using CRA.AuthService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CRA.AuthService.Api.Health;

internal sealed class AuthReadiness(AuthDbContext database) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await database.Database.CanConnectAsync(deadline.Token).ConfigureAwait(false) &&
                !(await database.Database.GetPendingMigrationsAsync(deadline.Token).ConfigureAwait(false)).Any()
                ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Auth storage requires migration or recovery.");
        }
        catch (Exception exception) when (exception is System.Data.Common.DbException or TimeoutException or OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Auth storage is unavailable.");
        }
    }
}
