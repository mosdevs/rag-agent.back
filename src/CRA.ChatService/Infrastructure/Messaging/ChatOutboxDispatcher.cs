using CRA.ChatService.Infrastructure.Persistence;
using CRA.Shared.Kernel.Messaging;
using CRA.Shared.Observability.Tracing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace CRA.ChatService.Infrastructure.Messaging;

/// <summary>At-least-once dispatch; stable IDs make replay safe across crashes and replicas.</summary>
public sealed partial class ChatOutboxDispatcher(IServiceScopeFactory scopeFactory, TimeProvider timeProvider,
    ILogger<ChatOutboxDispatcher> logger) : BackgroundService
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
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                DispatchFailed(logger);
                failures = Math.Min(4, failures + 1);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 2 * (1 << failures))), timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public async Task<int> DispatchBatchAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ChatMongoStore>();
        var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>();
        var updater = scope.ServiceProvider.GetRequiredService<ChatProjectionUpdater>();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var batch = await store.Outbox.Find(x => x.DispatchedAt == null && !x.Quarantined && x.NextAttemptAt <= now)
            .SortBy(x => x.OccurredAt).ThenBy(x => x.Id).Limit(20).ToListAsync(cancellationToken).ConfigureAwait(false);
        var delivered = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        foreach (var document in batch)
        {
            using var activity = DurableTraceContext.Start("chat.outbox.dispatch", document.TraceParent);
            try
            {
                var notification = ChatChangedV1.FromOutbox(document);
                await updater.ApplyAsync(notification, deadline.Token).ConfigureAwait(false);
                await publisher.PublishAsync(notification, "chat." + notification.Kind, deadline.Token).ConfigureAwait(false);
                await store.Outbox.UpdateOneAsync(x => x.Id == document.Id && x.DispatchedAt == null,
                    Builders<ChatOutboxDocument>.Update.Set(x => x.DispatchedAt, timeProvider.GetUtcNow().UtcDateTime),
                    cancellationToken: deadline.Token).ConfigureAwait(false);
                delivered++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                scope.ServiceProvider.GetRequiredService<ChatDbContext>().ChangeTracker.Clear();
                DispatchFailed(logger);
                // Keep poisoned notifications durably quarantined for operator repair; never silently drop them.
                var attempts = document.Attempts + 1;
                var retryAt = timeProvider.GetUtcNow().AddSeconds(Math.Min(300, 2 * (1 << Math.Min(attempts, 7)))).UtcDateTime;
                var failed = await store.Outbox.FindOneAndUpdateAsync(
                    Builders<ChatOutboxDocument>.Filter.Where(x => x.Id == document.Id && x.DispatchedAt == null),
                    Builders<ChatOutboxDocument>.Update.Inc(x => x.Attempts, 1).Max(x => x.NextAttemptAt, retryAt),
                    new FindOneAndUpdateOptions<ChatOutboxDocument, ChatOutboxDocument> { ReturnDocument = ReturnDocument.After },
                    cancellationToken).ConfigureAwait(false);
                if (failed?.Attempts >= 10)
                {
                    await store.Outbox.UpdateOneAsync(x => x.Id == document.Id && x.DispatchedAt == null,
                        Builders<ChatOutboxDocument>.Update.Set(x => x.Quarantined, true),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                if (deadline.IsCancellationRequested) break;
            }
        }
        return delivered;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chat outbox dispatch failed; retained notifications require retry or repair.")]
    private static partial void DispatchFailed(ILogger logger);
}
