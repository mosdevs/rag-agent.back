using CRA.FileService.Domain.Entities;

namespace CRA.FileService.Application.Contracts;

public sealed record FileResponse(Guid Id, string OriginalName, string MimeType, long SizeBytes, string Status,
    int Progress, int ChunkCount, string? ErrorCode, DateTimeOffset CreatedAt, long Version)
{
    public static FileResponse FromFile(UploadedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return new(file.Id, file.OriginalName, file.MimeType, file.SizeBytes, file.Status.ToString().ToLowerInvariant(),
            file.Progress, file.ChunkCount, file.ErrorCode, file.CreatedAt, file.Version);
    }
}

public sealed record FilePageResponse(IReadOnlyList<FileResponse> Items, int Offset, int Limit);
public sealed record FileDownload(Stream Content, string MimeType, string OriginalName);

/// <summary>Content-free confirmation of one immutable extraction generation by an authorized ingestion service.</summary>
public sealed record FileIngestionAcknowledgment(Guid MessageId, Guid FileId, Guid UserId, long Version,
    string ExtractedTextHash, int ChunkCount, Guid CorrelationId, Guid? CausationId, int ContractVersion = 1);
