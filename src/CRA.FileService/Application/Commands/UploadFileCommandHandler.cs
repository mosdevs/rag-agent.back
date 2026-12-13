using System.Buffers;
using CRA.FileService.Application.Contracts;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Domain.Entities;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;

namespace CRA.FileService.Application.Commands;

public sealed class UploadFileCommandHandler(IFileRepository files, IFileStorage storage, ITextExtractor extractor,
    TimeProvider timeProvider) : ICommandHandler<UploadFileCommand, FileResponse>
{
    public async Task<Result<FileResponse>> Handle(UploadFileCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.UserId == Guid.Empty || !UploadedFile.IsValidName(request.OriginalName) ||
            !UploadedFile.IsSupportedFormat(request.OriginalName, request.MimeType) || request.Content is null || !request.Content.CanRead)
            return Result.Fail<FileResponse>(Errors.BadRequest("A valid PDF, DOCX or TXT upload is required."));

        var staged = request.Content;
        FileStream? temporary = staged.CanSeek ? null : CreateStagingFile();
        using var temporaryLifetime = temporary;
        long startPosition = 0;
        long size;
        try
        {
            if (temporary is null)
            {
                startPosition = staged.Position;
                size = staged.Length - startPosition;
            }
            else
            {
                await CopyBoundedAsync(staged, temporary, cancellationToken).ConfigureAwait(false);
                size = temporary.Length;
                staged = temporary;
            }
            if (size <= 0) return Result.Fail<FileResponse>(Errors.BadRequest("Empty files are not supported."));
            if (size > UploadedFile.MaxSizeBytes) return Result.Fail<FileResponse>(Errors.BadRequest("File exceeds the maximum allowed size."));
            staged.Position = temporary is null ? startPosition : 0;
            await extractor.ValidateAsync(staged, request.OriginalName.Trim(), request.MimeType, cancellationToken).ConfigureAwait(false);
            staged.Position = temporary is null ? startPosition : 0;
        }
        catch (FileContentException)
        {
            return Result.Fail<FileResponse>(Errors.BadRequest("The file content or size is invalid."));
        }

        var id = Guid.NewGuid();
        var file = UploadedFile.Create(id, request.UserId, request.OriginalName, request.MimeType,
            size, id.ToString("N"), timeProvider.GetUtcNow());
        await files.CreateAsync(file, cancellationToken).ConfigureAwait(false);
        try
        {
            await storage.WriteAsync(file.GridFsId, staged, file.MimeType, cancellationToken).ConfigureAwait(false);
            if (!await files.CompleteUploadAsync(id, request.UserId, size, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false))
                return Result.Fail<FileResponse>(Errors.Conflict("The upload is no longer available."));
        }
        catch
        {
            // The reservation survives crashes/cancellation. Abort only affects still-uploading rows.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await files.AbortUploadAsync(id, request.UserId, timeProvider.GetUtcNow(), cleanup.Token).ConfigureAwait(false);
            throw;
        }
        var committed = await files.FindOwnedAsync(id, request.UserId, cancellationToken).ConfigureAwait(false);
        return committed is null ? Result.Fail<FileResponse>(Errors.NotFound("File")) : Result.Ok(FileResponse.FromFile(committed));
    }

    private static async Task CopyBoundedAsync(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long total = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0) return;
                total += read;
                if (total > UploadedFile.MaxSizeBytes) throw new FileContentException("The upload exceeds the configured limit.");
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static FileStream CreateStagingFile()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(Path.GetTempPath(), "cra-upload-" + Guid.NewGuid().ToString("N")), options);
    }
}
