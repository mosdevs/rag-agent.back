using CRA.FileService.Infrastructure.Persistence;
using CRA.FileService.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CRA.FileService.Api.Health;

internal sealed class FileReadiness(FileDbContext database, IOptions<FileStorageOptions> storage) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (!await database.Database.CanConnectAsync(deadline.Token).ConfigureAwait(false) ||
                (await database.Database.GetPendingMigrationsAsync(deadline.Token).ConfigureAwait(false)).Any())
                return HealthCheckResult.Unhealthy("File storage requires migration or recovery.");
            var settings = MongoClientSettings.FromConnectionString(storage.Value.ConnectionString);
            settings.ServerSelectionTimeout = TimeSpan.FromSeconds(3);
            var mongo = new MongoClient(settings).GetDatabase(storage.Value.DatabaseName);
            await mongo.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: deadline.Token).ConfigureAwait(false);
            return HealthCheckResult.Healthy();
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException or OperationCanceledException or System.Data.Common.DbException)
        {
            return HealthCheckResult.Unhealthy();
        }
    }
}
