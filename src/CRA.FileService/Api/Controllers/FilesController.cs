using CRA.FileService.Api.Middleware;
using CRA.FileService.Api.Uploads;
using CRA.FileService.Application.Commands;
using CRA.FileService.Application.Contracts;
using CRA.FileService.Application.Queries;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace CRA.FileService.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/files")]
public sealed class FilesController(ISender sender) : ControllerBase
{
    public const long MaximumFileBytes = 50L * 1024 * 1024;
    public const long MaximumRequestBytes = MaximumFileBytes + 64 * 1024;
    private Guid UserId => Guid.Parse(User.FindFirst("sub")?.Value ?? throw new InvalidOperationException("Missing subject."));

    /// <summary>Streams one private PDF, DOCX or TXT into quarantine for asynchronous scanning.</summary>
    [HttpPost("upload")]
    [DisableFormBinding]
    [RequestSizeLimit(MaximumRequestBytes)]
    [ProducesResponseType<FileResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [Consumes("multipart/form-data")]
    public async Task<IActionResult> Upload(CancellationToken cancellationToken)
    {
        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var mediaType) ||
            !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            !mediaType.Boundary.HasValue || mediaType.Boundary.Length > 128)
            return Problem(statusCode: 400, title: "A multipart file is required");
        if (Request.ContentLength > MaximumRequestBytes) return Problem(statusCode: 413, title: "File is too large");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var reader = new MultipartReader(HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value!, Request.Body)
        {
            HeadersCountLimit = 16,
            HeadersLengthLimit = 16 * 1024,
            BodyLengthLimit = MaximumRequestBytes
        };
        var section = await reader.ReadNextSectionAsync(deadline.Token).ConfigureAwait(false);
        if (section is null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
            !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase) ||
            !disposition.Name.Equals("\"file\"", StringComparison.OrdinalIgnoreCase) && !disposition.Name.Equals("file", StringComparison.OrdinalIgnoreCase) ||
            (!disposition.FileName.HasValue && !disposition.FileNameStar.HasValue))
            return Problem(statusCode: 400, title: "One file field is required");

        // Validate the complete multipart envelope before reserving canonical metadata.
        // Disk staging bounds memory and prevents malformed extra sections leaving an accepted upload.
        var path = Path.Combine(Path.GetTempPath(), "cra-upload-" + Guid.NewGuid().ToString("N"));
        var fileOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 64 * 1024,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var staged = new FileStream(path, fileOptions);
        await using var stagedLifetime = staged.ConfigureAwait(false);
        var buffer = new byte[64 * 1024];
        long size = 0;
        while (true)
        {
            var read = await section.Body.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            if (read == 0) break;
            size += read;
            if (size > MaximumFileBytes) return Problem(statusCode: 413, title: "File is too large");
            await staged.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
        }
        if (await reader.ReadNextSectionAsync(deadline.Token).ConfigureAwait(false) is not null)
            return Problem(statusCode: 400, title: "Only one file field is accepted");
        staged.Position = 0;
        var name = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value ?? string.Empty;
        var result = await sender.Send(new UploadFileCommand(UserId, name, section.ContentType ?? string.Empty, staged), deadline.Token).ConfigureAwait(false);
        return result.IsSuccess ? CreatedAtAction(nameof(GetFile), new { id = result.Value.Id }, result.Value)
            : FileProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Lists the current user's files in descending creation order.</summary>
    [HttpGet]
    [ProducesResponseType<FilePageResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetFiles(CancellationToken cancellationToken, int offset = 0, int limit = 50)
    {
        var result = await sender.Send(new GetUserFilesQuery(UserId, offset, limit), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : FileProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Returns private file metadata, including extraction and indexing status.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<FileResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetFile(Guid id, CancellationToken cancellationToken)
    {
        var result = await sender.Send(new GetFileQuery(UserId, id), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : FileProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Downloads a scanned owned file as an attachment; quarantined content is unavailable.</summary>
    [HttpGet("{id:guid}/download")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public Task<IActionResult> Download(Guid id, CancellationToken cancellationToken) =>
        ReadOwnedFileAsync(new DownloadFileQuery(UserId, id), cancellationToken);

    /// <summary>Returns only the current caller's scanned, extracted text for this chat turn.</summary>
    [HttpGet("internal/{id:guid}/attachment")]
    [Produces("text/plain")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Attachment(Guid id, CancellationToken cancellationToken) =>
        ReadOwnedFileAsync(new DownloadFileQuery(UserId, id) { ForChat = true }, cancellationToken);

    private async Task<IActionResult> ReadOwnedFileAsync(DownloadFileQuery query, CancellationToken cancellationToken)
    {
        var result = await sender.Send(query, cancellationToken).ConfigureAwait(false);
        if (result.IsFailed) return FileProblemResults.FromFailure(this, result.Errors);
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = "no-store";
        return File(result.Value.Content, result.Value.MimeType, result.Value.OriginalName);
    }

    /// <summary>Tombstones an owned file and queues durable blob and index deletion.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var result = await sender.Send(new DeleteFileCommand(UserId, id), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? NoContent() : FileProblemResults.FromFailure(this, result.Errors);
    }
}
