using CRA.FileService.Application.Contracts;
using CRA.FileService.Application.Interfaces;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;

namespace CRA.FileService.Application.Queries;

public sealed class GetFileQueryHandler(IFileRepository files) : IQueryHandler<GetFileQuery, FileResponse>
{
    public async Task<Result<FileResponse>> Handle(GetFileQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var file = await files.FindOwnedAsync(request.FileId, request.UserId, cancellationToken).ConfigureAwait(false);
        return file is null ? Result.Fail<FileResponse>(Errors.NotFound("File")) : Result.Ok(FileResponse.FromFile(file));
    }
}

public sealed class GetUserFilesQueryHandler(IFileRepository files) : IQueryHandler<GetUserFilesQuery, FilePageResponse>
{
    public async Task<Result<FilePageResponse>> Handle(GetUserFilesQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var items = await files.ListOwnedAsync(request.UserId, request.Offset, request.Limit, cancellationToken).ConfigureAwait(false);
        return Result.Ok(new FilePageResponse(items.Select(FileResponse.FromFile).ToArray(), request.Offset, request.Limit));
    }
}

public sealed class DownloadFileQueryHandler(IFileRepository files, IFileStorage storage) : IQueryHandler<DownloadFileQuery, FileDownload>
{
    public async Task<Result<FileDownload>> Handle(DownloadFileQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var file = await files.FindOwnedAsync(request.FileId, request.UserId, cancellationToken).ConfigureAwait(false);
        if (file is null) return Result.Fail<FileDownload>(Errors.NotFound("File"));
        if (!file.CanDownload) return Result.Fail<FileDownload>(Errors.Conflict("The file has not passed processing."));
        var blob = request.ForChat ? file.ExtractedTextId : file.GridFsId;
        var stream = await storage.OpenReadAsync(blob, cancellationToken).ConfigureAwait(false);
        return Result.Ok(new FileDownload(stream, request.ForChat ? "text/plain; charset=utf-8" : file.MimeType, file.OriginalName));
    }
}

public sealed class GetExtractedTextQueryHandler(IFileRepository files, IFileStorage storage) : IQueryHandler<GetExtractedTextQuery, FileDownload>
{
    public async Task<Result<FileDownload>> Handle(GetExtractedTextQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var file = await files.FindOwnedAsync(request.FileId, request.UserId, cancellationToken).ConfigureAwait(false);
        if (file is null) return Result.Fail<FileDownload>(Errors.NotFound("File"));
        if (!file.CanDownload) return Result.Fail<FileDownload>(Errors.Conflict("The file has not passed processing."));
        if (file.ExtractionVersion != request.Version)
            return Result.Fail<FileDownload>(Errors.Conflict("The ingestion generation no longer matches this file."));
        var stream = await storage.OpenReadAsync(file.ExtractedTextId, cancellationToken).ConfigureAwait(false);
        return Result.Ok(new FileDownload(stream, "text/plain; charset=utf-8", file.Id.ToString("N") + ".txt"));
    }
}
