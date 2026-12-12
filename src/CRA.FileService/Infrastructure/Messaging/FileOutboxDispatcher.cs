using CRA.Shared.Messaging.Contracts.Files;
using CRA.FileService.Application.Interfaces;
using System.Text.Json;
using CRA.FileService.Infrastructure.Persistence;
using CRA.Shared.Kernel.Messaging;
using CRA.Shared.Observability.Tracing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CRA.FileService.Infrastructure.Messaging;

public sealed partial class FileOutboxDispatcher(IServiceScopeFactory scopeFactory, TimeProvider timeProvider,
    ILogger<FileOutboxDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await DispatchBatchAsync(stoppingToken).ConfigureAwait(false); failures = 0; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception) { DispatchFailed(logger); failures = Math.Min(failures + 1, 5); }
            try { await Task.Delay(TimeSpan.FromSeconds(2 * (1 << failures)), timeProvider, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public async Task<int> DispatchBatchAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FileDbContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>();
        var externalRag = scope.ServiceProvider.GetService<IExternalRagDelivery>();
        var now = timeProvider.GetUtcNow();
        var lease = Guid.NewGuid();
        List<FileOutboxEntry> rows;
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            rows = await db.Outbox.FromSqlInterpolated($"SELECT * FROM files.\"Outbox\" WHERE \"DispatchedAt\" IS NULL AND NOT \"Quarantined\" AND \"NextAttemptAt\" <= {now} AND (\"LeaseUntil\" IS NULL OR \"LeaseUntil\" < {now}) ORDER BY \"OccurredAt\", \"Id\" LIMIT 5 FOR UPDATE SKIP LOCKED")
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in rows) { row.LeaseId = lease; row.LeaseUntil = now.AddMinutes(3); }
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        db.ChangeTracker.Clear();
        var count = 0;
        foreach (var row in rows)
        {
            using var activity = DurableTraceContext.Start("files.outbox.dispatch", row.TraceParent);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(UsesExternalRag(row, externalRag) ? 30 : 10));
                await PublishAsync(row, publisher, externalRag, deadline.Token).ConfigureAwait(false);
                await db.Outbox.Where(x => x.Id == row.Id && x.LeaseId == lease && x.DispatchedAt == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.DispatchedAt, timeProvider.GetUtcNow())
                        .SetProperty(x => x.LeaseId, (Guid?)null).SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null), cancellationToken).ConfigureAwait(false);
                count++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                DispatchFailed(logger);
                var attempts = row.Attempts + 1;
                var retry = timeProvider.GetUtcNow().AddSeconds(Math.Min(300, 2 * (1 << Math.Min(attempts, 7))));
                await db.Outbox.Where(x => x.Id == row.Id && x.LeaseId == lease && x.DispatchedAt == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.Attempts, attempts).SetProperty(x => x.NextAttemptAt, retry)
                        .SetProperty(x => x.Quarantined, attempts >= 10).SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null), cancellationToken).ConfigureAwait(false);
            }
        }
        return count;
    }

    private static bool UsesExternalRag(FileOutboxEntry row, IExternalRagDelivery? externalRag) =>
        externalRag?.Enabled == true && row.Kind is "rag.document.ready" or "file.document.deleted";

    private static Task PublishAsync(FileOutboxEntry row, IMessagePublisher publisher, IExternalRagDelivery? externalRag,
        CancellationToken cancellationToken)
    {
        if (externalRag is { Enabled: true } && row.Kind is "rag.document.ready" or "file.document.deleted")
            return externalRag.DeliverAsync(new ExternalRagNotification(row.Id,
                row.Kind == "rag.document.ready" ? ExternalRagOperation.Ingest : ExternalRagOperation.Delete, row.Payload), cancellationToken);
        return row.Kind switch
        {
            "file.document.uploaded" => publisher.PublishAsync(Read<DocumentUploadedV1>(row), row.Kind, cancellationToken),
            "file.document.processed" => publisher.PublishAsync(Read<DocumentProcessingCompletedV1>(row), row.Kind, cancellationToken),
            "file.document.failed" => publisher.PublishAsync(Read<DocumentProcessingFailedV1>(row), row.Kind, cancellationToken),
            "rag.document.ready" => publisher.PublishAsync(Read<DocumentReadyForIngestionV1>(row), row.Kind, cancellationToken),
            "file.document.deleted" => publisher.PublishAsync(Read<DocumentDeletedV1>(row), row.Kind, cancellationToken),
            _ => throw new InvalidOperationException("Unknown durable file notification.")
        };
    }

    private static T Read<T>(FileOutboxEntry row) => JsonSerializer.Deserialize<T>(row.Payload)
        ?? throw new InvalidOperationException("Invalid durable file notification.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "File notification dispatch failed; durable work retained for retry or repair.")]
    private static partial void DispatchFailed(ILogger logger);
}
