using CRA.FileService.Application.Commands;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Domain.Entities;
using CRA.FileService.Infrastructure.Persistence;
using CRA.Shared.Observability.Tracing;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CRA.FileService.Infrastructure.Processing;

/// <summary>Database-backed work survives process/broker outages. Processing handlers acquire per-file leases.</summary>
public sealed partial class FileProcessingWorker(IServiceScopeFactory scopeFactory, TimeProvider timeProvider,
    ILogger<FileProcessingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunBatchAsync(stoppingToken).ConfigureAwait(false); failures = 0; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception) { WorkFailed(logger); failures = Math.Min(failures + 1, 5); }
            try { await Task.Delay(TimeSpan.FromSeconds(2 * (1 << failures)), timeProvider, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public async Task<int> RunBatchAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FileDbContext>();
        var now = timeProvider.GetUtcNow();
        var pending = await (from file in db.Files.AsNoTracking()
                             join work in db.Work.AsNoTracking() on file.Id equals work.FileId
                             where file.Status == FileStatus.Processing && work.NextAttemptAt <= now &&
                                 (work.LeaseUntil == null || work.LeaseUntil < now)
                             orderby work.NextAttemptAt, file.Id
                             select new { file.Id, file.UserId, work.TraceParent }).Take(5).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var item in pending)
        {
            using var activity = DurableTraceContext.Start("files.process", item.TraceParent);
            // Separate contexts per use case, with a durable lease inside the handler rather than a long SQL transaction.
            using var processingScope = scopeFactory.CreateScope();
            await processingScope.ServiceProvider.GetRequiredService<ISender>()
                .Send(new ProcessFileCommand(item.UserId, item.Id), cancellationToken).ConfigureAwait(false);
        }
        await ReconcileAsync(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
        return pending.Count;
    }

    public async Task ReconcileAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        var db = services.GetRequiredService<FileDbContext>();
        var repository = services.GetRequiredService<FileRepository>();
        var storage = services.GetRequiredService<IFileStorage>();
        var now = timeProvider.GetUtcNow();
        var expired = await db.Files.AsNoTracking().Where(x => x.Status == FileStatus.Uploading && x.CreatedAt < now.AddMinutes(-30))
            .OrderBy(x => x.CreatedAt).Take(10).Select(x => new { x.Id, x.UserId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in expired)
            await repository.AbortUploadAsync(row.Id, row.UserId, now, cancellationToken).ConfigureAwait(false);

        var cleanup = await (from file in db.Files.AsNoTracking()
                             join work in db.Work.AsNoTracking() on file.Id equals work.FileId
                             where (file.Status == FileStatus.Deleted || file.Status == FileStatus.Failed) &&
                                 work.CleanupCompletedAt == null && !work.CleanupQuarantined && work.CleanupAfter <= now
                             orderby work.CleanupAfter, file.Id
                             select new { File = file, Work = work }).Take(10).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in cleanup)
        {
            try
            {
                // Both identities were reserved before upload; idempotent removal also catches interrupted/partial writes.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                await storage.DeleteAsync(row.File.GridFsId, deadline.Token).ConfigureAwait(false);
                await storage.DeleteAsync(row.File.ExtractedTextId, deadline.Token).ConfigureAwait(false);
                await db.Work.Where(x => x.FileId == row.File.Id && x.CleanupCompletedAt == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.CleanupCompletedAt, now), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                WorkFailed(logger);
                var attempts = row.Work.CleanupAttempts + 1;
                var retry = now.AddSeconds(Math.Min(300, 2 * (1 << Math.Min(attempts, 7))));
                await db.Work.Where(x => x.FileId == row.File.Id && x.CleanupCompletedAt == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.CleanupAttempts, attempts)
                        .SetProperty(x => x.CleanupAfter, retry).SetProperty(x => x.CleanupQuarantined, attempts >= 10), cancellationToken).ConfigureAwait(false);
            }
        }

        var mirror = services.GetRequiredService<FileProgressMirror>();
        var changed = await (from file in db.Files.AsNoTracking()
                             join work in db.Work.AsNoTracking() on file.Id equals work.FileId
                             where file.Version > work.MirroredVersion
                             orderby file.UpdatedAt, file.Id
                             select file).Take(20).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var file in changed)
        {
            await mirror.ApplyAsync(file, cancellationToken).ConfigureAwait(false);
            await db.Work.Where(x => x.FileId == file.Id && x.MirroredVersion < file.Version)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.MirroredVersion, file.Version), cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "File background work failed; durable work retained for retry or repair.")]
    private static partial void WorkFailed(ILogger logger);
}
