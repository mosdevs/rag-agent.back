using System.Text;
using CRA.FileService.Application.Interfaces;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;

namespace CRA.FileService.Application.Commands;

public sealed class DeleteFileCommandHandler(IFileRepository files, TimeProvider timeProvider) : ICommandHandler<DeleteFileCommand>
{
    public async Task<Result> Handle(DeleteFileCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await files.MarkDeletedOwnedAsync(request.FileId, request.UserId, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false)
            ? Result.Ok() : Result.Fail(Errors.NotFound("File"));
    }
}

public sealed class ProcessFileCommandHandler(IFileRepository files, IFileStorage storage, ITextExtractor extractor,
    IVirusScanner scanner, TimeProvider timeProvider) : ICommandHandler<ProcessFileCommand>
{
    public async Task<Result> Handle(ProcessFileCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var leaseId = Guid.NewGuid();
        var now = timeProvider.GetUtcNow();
        var file = await files.TryClaimProcessingAsync(request.FileId, request.UserId, leaseId, now,
            now.AddMinutes(5), cancellationToken).ConfigureAwait(false);
        if (file is null) return Result.Ok(); // Duplicate delivery, another worker or deletion: no effects.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        try
        {
            VirusScanResult scan;
            var scanContent = await storage.OpenReadAsync(file.GridFsId, token).ConfigureAwait(false);
            await using (scanContent.ConfigureAwait(false))
                scan = await scanner.ScanAsync(scanContent, token).ConfigureAwait(false);
            if (scan != VirusScanResult.Clean)
            {
                await FailAsync(scan == VirusScanResult.Infected ? "SCAN_INFECTED" : "SCANNER_UNAVAILABLE",
                    scan == VirusScanResult.Unavailable).ConfigureAwait(false);
                return Result.Ok();
            }

            ExtractedText extracted;
            var extractContent = await storage.OpenReadAsync(file.GridFsId, token).ConfigureAwait(false);
            await using (extractContent.ConfigureAwait(false))
                extracted = await extractor.ExtractAsync(extractContent, file.MimeType, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(extracted.Content)) throw new FileContentException("The file contains no extractable text.");
            using var text = new MemoryStream(Encoding.UTF8.GetBytes(extracted.Content), writable: false);
            await storage.WriteAsync(file.ExtractedTextId, text, "text/plain", token).ConfigureAwait(false);
            var completed = await files.CompleteProcessingAsync(file.Id, file.UserId, leaseId, file.ExtractedTextId,
                extracted.Sha256, timeProvider.GetUtcNow(), token).ConfigureAwait(false);
            if (!completed && await files.FindOwnedAsync(file.Id, file.UserId, token).ConfigureAwait(false) is null)
                await storage.DeleteAsync(file.ExtractedTextId, token).ConfigureAwait(false);
            return Result.Ok();
        }
        catch (FileContentException)
        {
            await FailAsync("INVALID_CONTENT", false).ConfigureAwait(false);
            return Result.Ok();
        }
        catch (OperationCanceledException)
        {
            // Providers can enforce a shorter deadline than the overall processing lease.
            await FailAsync("PROCESSING_TIMEOUT", true).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return Result.Ok();
        }
        catch (IOException)
        {
            await FailAsync("STORAGE_UNAVAILABLE", true).ConfigureAwait(false);
            return Result.Ok();
        }
        catch (TimeoutException)
        {
            await FailAsync("PROCESSING_TIMEOUT", true).ConfigureAwait(false);
            return Result.Ok();
        }

        async Task FailAsync(string errorCode, bool retryable)
        {
            // Record failure independently of request cancellation without ever releasing quarantined content.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var failedAt = timeProvider.GetUtcNow();
            await files.FailProcessingAsync(file.Id, file.UserId, leaseId, errorCode, retryable,
                failedAt, failedAt.AddSeconds(30), cleanup.Token).ConfigureAwait(false);
        }
    }
}

public sealed class AcknowledgeDocumentIngestionCommandHandler(IFileRepository files, TimeProvider timeProvider)
    : ICommandHandler<AcknowledgeDocumentIngestionCommand>
{
    public async Task<Result> Handle(AcknowledgeDocumentIngestionCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await files.AcknowledgeIngestionAsync(request.Acknowledgment, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return Result.Ok();
    }
}
