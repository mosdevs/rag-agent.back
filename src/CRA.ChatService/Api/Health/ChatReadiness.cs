using CRA.ChatService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MongoDB.Bson;

namespace CRA.ChatService.Api.Health;

internal sealed class ChatReadiness(ChatMongoStore store, IServiceScopeFactory scopeFactory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await store.Database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: cancellationToken).ConfigureAwait(false);
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            return await db.Database.CanConnectAsync(cancellationToken).ConfigureAwait(false) &&
                !(await db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).Any()
                ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Chat projections require migration or recovery.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return HealthCheckResult.Unhealthy("Chat storage is unavailable.");
        }
    }
}
