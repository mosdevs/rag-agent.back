using CRA.FileService.Domain.Events;
using CRA.Shared.Kernel.Domain;

namespace CRA.FileService.Domain.Entities;

public enum FileStatus { Uploading, Processing, Extracted, Ready, Failed, Deleted }

public sealed class UploadedFile : AggregateRoot<Guid>
{
    public const long MaxSizeBytes = 50L * 1024 * 1024;
    public Guid UserId { get; private set; }
    public string OriginalName { get; private set; } = string.Empty;
    public string MimeType { get; private set; } = string.Empty;
    public long SizeBytes { get; private set; }
    public string GridFsId { get; private set; } = string.Empty;
    public string ExtractedTextId { get; private set; } = string.Empty;
    public FileStatus Status { get; private set; }
    public int ChunkCount { get; private set; }
    public string? ExtractedTextHash { get; private set; }
    public long? ExtractionVersion { get; private set; }
    public int Progress { get; private set; }
    public string? ErrorCode { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public long Version { get; private set; }

    private UploadedFile() { }

    public static UploadedFile Create(Guid id, Guid userId, string originalName, string mimeType,
        long sizeBytes, string gridFsId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(mimeType);
        if (id == Guid.Empty || userId == Guid.Empty) throw new ArgumentException("File and owner identities are required.");
        if (!IsValidName(originalName)) throw new ArgumentException("A valid display name is required.", nameof(originalName));
        if (!IsSupportedFormat(originalName, mimeType)) throw new ArgumentException("Only PDF, DOCX and TXT formats are supported.", nameof(mimeType));
        if (sizeBytes < 0 || sizeBytes > MaxSizeBytes) throw new ArgumentOutOfRangeException(nameof(sizeBytes));
        if (string.IsNullOrWhiteSpace(gridFsId) || gridFsId.Length > 59) throw new ArgumentException("A storage identity is required.", nameof(gridFsId));
        return new UploadedFile
        {
            Id = id,
            UserId = userId,
            OriginalName = originalName.Trim(),
            MimeType = mimeType.ToLowerInvariant(),
            SizeBytes = sizeBytes,
            GridFsId = gridFsId,
            ExtractedTextId = gridFsId + "-text",
            Status = FileStatus.Uploading,
            CreatedAt = Utc(now),
            UpdatedAt = Utc(now),
            Version = 1
        };
    }

    public static bool IsValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 255 &&
        !name.Any(char.IsControl) && !name.Contains('/') && !name.Contains('\\') && name.Trim() is not "." and not "..";

    public static bool IsSupportedFormat(string? name, string? mimeType)
    {
        if (name is null || mimeType is null) return false;
        return (Path.GetExtension(name.Trim()).ToLowerInvariant(), mimeType.ToLowerInvariant()) switch
        {
            (".pdf", "application/pdf") => true,
            (".docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document") => true,
            (".txt", "text/plain") => true,
            _ => false
        };
    }

    public bool IsOwnedBy(Guid userId) => userId != Guid.Empty && UserId == userId && Status != FileStatus.Deleted;
    public bool CanDownload => Status is FileStatus.Extracted or FileStatus.Ready;

    public void CompleteUpload(long sizeBytes, DateTimeOffset now)
    {
        EnsureState(FileStatus.Uploading);
        if (sizeBytes <= 0 || sizeBytes > MaxSizeBytes) throw new ArgumentOutOfRangeException(nameof(sizeBytes));
        SizeBytes = sizeBytes;
        Status = FileStatus.Processing;
        Progress = 10;
        Advance(now);
        AddDomainEvent(new DocumentUploaded(Id, UserId, GridFsId, MimeType) { OccurredOn = now });
    }

    public void CompleteProcessing(string extractedTextId, string extractedTextHash, DateTimeOffset now)
    {
        EnsureState(FileStatus.Processing);
        ArgumentNullException.ThrowIfNull(extractedTextHash);
        if (extractedTextId != ExtractedTextId) throw new ArgumentException("The reserved extraction identity must be used.", nameof(extractedTextId));
        if (extractedTextHash.Length != 64 || !extractedTextHash.All(Uri.IsHexDigit))
            throw new ArgumentException("A SHA256 extraction hash is required.", nameof(extractedTextHash));
        ExtractedTextHash = extractedTextHash.ToLowerInvariant();
        Status = FileStatus.Extracted;
        Progress = 80;
        ErrorCode = null;
        Advance(now);
        ExtractionVersion = Version;
        AddDomainEvent(new DocumentProcessingCompleted(Id, UserId, ExtractedTextHash) { OccurredOn = now });
    }

    public void MarkReady(int chunkCount, DateTimeOffset now)
    {
        EnsureState(FileStatus.Extracted);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkCount);
        ChunkCount = chunkCount;
        Status = FileStatus.Ready;
        Progress = 100;
        Advance(now);
    }

    public void Fail(string errorCode, DateTimeOffset now)
    {
        if (Status is not (FileStatus.Uploading or FileStatus.Processing or FileStatus.Extracted))
            throw new InvalidOperationException("Only active uploads can fail.");
        ValidateErrorCode(errorCode);
        ErrorCode = errorCode;
        Status = FileStatus.Failed;
        Advance(now);
        AddDomainEvent(new DocumentProcessingFailed(Id, UserId, errorCode) { OccurredOn = now });
    }

    public void RecordRetry(string errorCode, DateTimeOffset now)
    {
        EnsureState(FileStatus.Processing);
        ValidateErrorCode(errorCode);
        ErrorCode = errorCode;
        Advance(now);
    }

    public void Delete(DateTimeOffset now)
    {
        if (Status == FileStatus.Deleted) return;
        Status = FileStatus.Deleted;
        ErrorCode = null;
        Advance(now);
        AddDomainEvent(new DocumentDeleted(Id, UserId) { OccurredOn = now });
    }

    private void EnsureState(FileStatus state)
    {
        if (Status != state) throw new InvalidOperationException("The file is not in the required processing state.");
    }

    private static void ValidateErrorCode(string errorCode)
    {
        if (string.IsNullOrWhiteSpace(errorCode) || errorCode.Length > 64 || errorCode.Any(c => c is not (>= 'A' and <= 'Z') and not '_'))
            throw new ArgumentException("A sanitized error code is required.", nameof(errorCode));
    }

    private void Advance(DateTimeOffset now)
    {
        Version++;
        UpdatedAt = Utc(now);
    }

    private static DateTimeOffset Utc(DateTimeOffset value) => new(value.UtcTicks - value.UtcTicks % 10, TimeSpan.Zero);
}
