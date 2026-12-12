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
