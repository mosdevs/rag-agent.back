using CRA.FileService.Application.Contracts;
using CRA.Shared.Kernel.Cqrs;

namespace CRA.FileService.Application.Queries;

public sealed record GetFileQuery(Guid UserId, Guid FileId) : IQuery<FileResponse>;
public sealed record GetUserFilesQuery(Guid UserId, int Offset = 0, int Limit = 50) : IQuery<FilePageResponse>;
public sealed record DownloadFileQuery(Guid UserId, Guid FileId) : IQuery<FileDownload>
{
    public bool ForChat { get; init; }
}
// API additionally restricts extracted text access to the internal RAG policy.
public sealed record GetExtractedTextQuery(Guid UserId, Guid FileId, long Version) : IQuery<FileDownload>;
