using System.Text.Json;
using CRA.AuthService.Infrastructure.Persistence;
using CRA.Shared.Kernel.Messaging;
using CRA.Shared.Observability.Tracing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CRA.AuthService.Infrastructure.Messaging;

public sealed partial class OutboxDispatcher(IServiceScopeFactory scopeFactory, TimeProvider timeProvider,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchBatchAsync(stoppingToken).ConfigureAwait(false);
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Never log provider exception bodies, SQL arguments, or event payloads.
                DeliveryFailed(logger);
                failures = Math.Min(failures + 1, 4);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * (1 << failures))), timeProvider, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<int> DispatchBatchAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>();
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        // Concurrent workers claim disjoint bounded batches; a crash rolls back the claim.
        var batch = await db.OutboxMessages.FromSqlRaw(
                "SELECT * FROM auth.\"OutboxMessages\" WHERE \"DispatchedAt\" IS NULL ORDER BY \"OccurredAt\", \"Id\" LIMIT 20 FOR UPDATE SKIP LOCKED")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        foreach (var message in batch)
        {
            using var activity = DurableTraceContext.Start("auth.outbox.dispatch", message.TraceParent);
            var notification = JsonSerializer.Deserialize<UserRegisteredV1>(message.Payload)
                ?? throw new InvalidOperationException("Invalid auth outbox payload.");
            await publisher.PublishAsync(notification, "auth.user.registered", deadline.Token).ConfigureAwait(false);
            message.DispatchedAt = timeProvider.GetUtcNow();
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return batch.Count;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth outbox delivery failed; pending messages will be retried.")]
    private static partial void DeliveryFailed(ILogger logger);
}
