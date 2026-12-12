using CRA.FileService.Domain.Entities;
using CRA.FileService.Application.Contracts;

namespace CRA.FileService.Application.Interfaces;

public interface IFileStorage
{
    Task WriteAsync(string storageId, Stream content, string mimeType, CancellationToken cancellationToken);
    Task<Stream> OpenReadAsync(string storageId, CancellationToken cancellationToken);
    Task DeleteAsync(string storageId, CancellationToken cancellationToken);
}

public sealed record ExtractedText(string Content, string Sha256);
public enum VirusScanResult { Clean, Infected, Unavailable }

public sealed class FileContentException(string message) : Exception(message);

public interface ITextExtractor
{
    Task ValidateAsync(Stream content, string originalName, string mimeType, CancellationToken cancellationToken);
    Task<ExtractedText> ExtractAsync(Stream content, string mimeType, CancellationToken cancellationToken);
}

public interface IVirusScanner
{
    Task<VirusScanResult> ScanAsync(Stream content, CancellationToken cancellationToken);
}

public interface IFileRepository
{
    // Creation reserves storage identities before external writes, allowing durable orphan cleanup.
    Task CreateAsync(UploadedFile file, CancellationToken cancellationToken);
    Task<bool> CompleteUploadAsync(Guid fileId, Guid userId, long sizeBytes, DateTimeOffset now, CancellationToken cancellationToken);
    Task AbortUploadAsync(Guid fileId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);
    Task<UploadedFile?> FindOwnedAsync(Guid fileId, Guid userId, CancellationToken cancellationToken);
    Task<IReadOnlyList<UploadedFile>> ListOwnedAsync(Guid userId, int offset, int limit, CancellationToken cancellationToken);
    Task<UploadedFile?> TryClaimProcessingAsync(Guid fileId, Guid userId, Guid leaseId, DateTimeOffset now,
        DateTimeOffset leaseUntil, CancellationToken cancellationToken);
    Task<bool> CompleteProcessingAsync(Guid fileId, Guid userId, Guid leaseId, string extractedTextId,
        string extractedTextHash, DateTimeOffset now, CancellationToken cancellationToken);
    Task<bool> FailProcessingAsync(Guid fileId, Guid userId, Guid leaseId, string errorCode, bool retryable,
        DateTimeOffset now, DateTimeOffset nextAttemptAt, CancellationToken cancellationToken);
    Task AcknowledgeIngestionAsync(FileIngestionAcknowledgment acknowledgment, DateTimeOffset now, CancellationToken cancellationToken);
    Task<bool> MarkDeletedOwnedAsync(Guid fileId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);
}
