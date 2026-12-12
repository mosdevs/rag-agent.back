using CRA.Shared.Messaging.Contracts.Files;
using System.Text.Json;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Application.Contracts;
using CRA.FileService.Application.Validators;
using CRA.FileService.Domain.Entities;
using CRA.FileService.Infrastructure.Messaging;
using CRA.Shared.Observability.Tracing;
using Microsoft.EntityFrameworkCore;

namespace CRA.FileService.Infrastructure.Persistence;

/// <summary>Every mutation locks the canonical file before changing its work and notifications in the same transaction.</summary>
public sealed class FileRepository(FileDbContext db) : IFileRepository
{
    public async Task CreateAsync(UploadedFile file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        db.Files.Add(file);
        db.Work.Add(new FileWork { FileId = file.Id, NextAttemptAt = file.CreatedAt, TraceParent = DurableTraceContext.Capture() });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        db.ChangeTracker.Clear();
    }

    public Task<UploadedFile?> FindOwnedAsync(Guid fileId, Guid userId, CancellationToken cancellationToken) =>
        db.Files.AsNoTracking().SingleOrDefaultAsync(x => x.Id == fileId && x.UserId == userId && x.Status != FileStatus.Deleted, cancellationToken);

    public async Task<IReadOnlyList<UploadedFile>> ListOwnedAsync(Guid userId, int offset, int limit, CancellationToken cancellationToken) =>
        await db.Files.AsNoTracking().Where(x => x.UserId == userId && x.Status != FileStatus.Deleted)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Skip(Math.Clamp(offset, 0, 10_000)).Take(Math.Clamp(limit, 1, 100)).ToListAsync(cancellationToken).ConfigureAwait(false);

    public Task<bool> CompleteUploadAsync(Guid fileId, Guid userId, long sizeBytes, DateTimeOffset now, CancellationToken cancellationToken) =>
        MutateAsync(fileId, userId, (file, work) =>
        {
            if (file.Status != FileStatus.Uploading) return false;
            file.CompleteUpload(sizeBytes, now);
            work.NextAttemptAt = now;
            Enqueue(file.Id, "file.document.uploaded", new DocumentUploadedV1(Guid.NewGuid(), file.Id, file.UserId,
                file.Version, file.MimeType, now, file.Id, null), now);
            return true;
        }, cancellationToken);

    public async Task AbortUploadAsync(Guid fileId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await MutateAsync(fileId, userId, (file, work) =>
        {
            if (file.Status != FileStatus.Uploading) return false;
            file.Fail("UPLOAD_INTERRUPTED", now);
            ScheduleCleanup(work, now);
            FailedNotification(file, now);
            return true;
        }, cancellationToken).ConfigureAwait(false);

    public async Task<UploadedFile?> TryClaimProcessingAsync(Guid fileId, Guid userId, Guid leaseId, DateTimeOffset now,
        DateTimeOffset leaseUntil, CancellationToken cancellationToken)
    {
        UploadedFile? claimed = null;
        await MutateAsync(fileId, userId, (file, work) =>
        {
            if (file.Status != FileStatus.Processing || work.NextAttemptAt > now || work.LeaseUntil > now) return false;
            if (work.Attempts >= 10)
            {
                file.Fail("PROCESSING_RETRIES_EXHAUSTED", now);
                ScheduleCleanup(work, now);
                FailedNotification(file, now);
                return true;
            }
            work.LeaseId = leaseId;
            work.LeaseUntil = leaseUntil;
            work.Attempts++;
            claimed = file;
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return claimed;
    }

    public Task<bool> CompleteProcessingAsync(Guid fileId, Guid userId, Guid leaseId, string extractedTextId,
        string extractedTextHash, DateTimeOffset now, CancellationToken cancellationToken) =>
        MutateAsync(fileId, userId, (file, work) =>
        {
            if (!OwnsLease(file, work, leaseId, now)) return false;
            file.CompleteProcessing(extractedTextId, extractedTextHash, now);
            work.LeaseId = null;
            work.LeaseUntil = null;
            Enqueue(file.Id, "file.document.processed", new DocumentProcessingCompletedV1(Guid.NewGuid(), file.Id,
                file.UserId, file.Version, file.ExtractedTextHash!, now, file.Id, null), now);
            Enqueue(file.Id, "rag.document.ready", new DocumentReadyForIngestionV1(Guid.NewGuid(), file.Id, file.UserId, file.ExtractionVersion!.Value,
                "user_upload", $"/api/files/internal/{file.Id}/extracted?userId={file.UserId}&version={file.ExtractionVersion.Value}",
                file.ExtractedTextHash!, "file-extraction-v1", now, file.Id, null), now);
            return true;
        }, cancellationToken);

    public Task<bool> FailProcessingAsync(Guid fileId, Guid userId, Guid leaseId, string errorCode, bool retryable,
        DateTimeOffset now, DateTimeOffset nextAttemptAt, CancellationToken cancellationToken) =>
        MutateAsync(fileId, userId, (file, work) =>
        {
            if (!OwnsLease(file, work, leaseId, now)) return false;
            if (retryable && work.Attempts < 10)
            {
                file.RecordRetry(errorCode, now);
                work.NextAttemptAt = nextAttemptAt;
            }
            else
            {
                file.Fail(errorCode, now);
                ScheduleCleanup(work, now);
                FailedNotification(file, now);
            }
            work.LeaseId = null;
            work.LeaseUntil = null;
            return true;
        }, cancellationToken);

    public Task<bool> MarkDeletedOwnedAsync(Guid fileId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        MutateAsync(fileId, userId, (file, work) =>
        {
            if (file.Status == FileStatus.Deleted) return false;
            file.Delete(now);
            ScheduleCleanup(work, now);
            Enqueue(file.Id, "file.document.deleted", new DocumentDeletedV1(Guid.NewGuid(), file.Id, file.UserId,
                file.Version, now, file.Id, null), now);
            return true;
        }, cancellationToken);

    public Task ApplyIngestedAsync(DocumentIngestedV1 message, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return AcknowledgeIngestionAsync(new FileIngestionAcknowledgment(message.MessageId, message.FileId, message.UserId,
            message.Version, message.ExtractedTextHash, message.ChunkCount, message.CorrelationId, message.CausationId,
            message.ContractVersion), now, cancellationToken);
    }

    public async Task AcknowledgeIngestionAsync(FileIngestionAcknowledgment message, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!new FileIngestionAcknowledgmentValidator().Validate(message).IsValid)
            throw new InvalidOperationException("Invalid ingestion acknowledgment.");
        // Serializes equal message identities even if a malformed producer changes the file identity between deliveries.
        db.ChangeTracker.Clear();
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({message.MessageId.ToString()}, 0))", cancellationToken).ConfigureAwait(false);
        if (await db.Inbox.AnyAsync(x => x.Id == message.MessageId, cancellationToken).ConfigureAwait(false)) return;
        var file = await LockFileAsync(message.FileId, message.UserId, cancellationToken).ConfigureAwait(false);
        if (file is not null && file.Status == FileStatus.Extracted && file.ExtractionVersion == message.Version &&
            string.Equals(file.ExtractedTextHash, message.ExtractedTextHash, StringComparison.OrdinalIgnoreCase))
            file.MarkReady(message.ChunkCount, now);
        db.Inbox.Add(new FileInboxEntry { Id = message.MessageId, ProcessedAt = now });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        db.ChangeTracker.Clear();
    }

    private async Task<bool> MutateAsync(Guid fileId, Guid userId, Func<UploadedFile, FileWork, bool> mutation,
        CancellationToken cancellationToken)
    {
        // This repository owns its scoped context and each semantic operation is a complete unit of work.
        db.ChangeTracker.Clear();
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        var file = await LockFileAsync(fileId, userId, cancellationToken).ConfigureAwait(false);
        if (file is null) return false;
        var work = await db.Work.SingleAsync(x => x.FileId == fileId, cancellationToken).ConfigureAwait(false);
        if (!mutation(file, work)) return false;
        file.ClearDomainEvents(); // Integration notifications are persisted explicitly above, never broker-published before commit.
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        return true;
    }

    private Task<UploadedFile?> LockFileAsync(Guid fileId, Guid userId, CancellationToken cancellationToken) =>
        db.Files.FromSqlInterpolated($"SELECT * FROM files.\"UploadedFiles\" WHERE \"Id\"={fileId} AND \"UserId\"={userId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

    private static bool OwnsLease(UploadedFile file, FileWork work, Guid leaseId, DateTimeOffset now) =>
        file.Status == FileStatus.Processing && work.LeaseId == leaseId && work.LeaseUntil >= now;

    private static void ScheduleCleanup(FileWork work, DateTimeOffset now)
    {
        var grace = now.AddMinutes(5);
        work.CleanupAfter = work.LeaseUntil.HasValue && work.LeaseUntil.Value.AddMinutes(1) > grace
            ? work.LeaseUntil.Value.AddMinutes(1) : grace;
        work.CleanupCompletedAt = null;
    }

    private void FailedNotification(UploadedFile file, DateTimeOffset now) => Enqueue(file.Id, "file.document.failed",
        new DocumentProcessingFailedV1(Guid.NewGuid(), file.Id, file.UserId, file.Version, file.ErrorCode!, now, file.Id, null), now);

    private void Enqueue<T>(Guid fileId, string kind, T payload, DateTimeOffset now) where T : class
    {
        var id = (Guid)(typeof(T).GetProperty("MessageId")?.GetValue(payload)
            ?? throw new InvalidOperationException("An integration message identity is required."));
        db.Outbox.Add(new FileOutboxEntry
        {
            Id = id,
            FileId = fileId,
            Kind = kind,
            Payload = JsonSerializer.Serialize(payload),
            OccurredAt = now,
            TraceParent = DurableTraceContext.Capture(),
            NextAttemptAt = now
        });
    }
}
