using CRA.FileService.Api.Middleware;
using CRA.FileService.Application.Commands;
using CRA.FileService.Application.Contracts;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CRA.FileService.Api.Controllers;

[ApiController]
[Authorize(Policy = "FileIngestionAcknowledge")]
[Route("api/files/internal")]
public sealed class IngestionAcknowledgmentsController(ISender sender) : ControllerBase
{
    /// <summary>Records completed external indexing; duplicates and stale versions cannot revive deleted files.</summary>
    [HttpPost("{id:guid}/ingested")]
    public async Task<IActionResult> Acknowledge(Guid id, FileIngestionAcknowledgment acknowledgment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(acknowledgment);
        if (id != acknowledgment.FileId) return Problem(statusCode: 400, title: "Invalid request");
        var result = await sender.Send(new AcknowledgeDocumentIngestionCommand(acknowledgment), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? NoContent() : FileProblemResults.FromFailure(this, result.Errors);
    }
}
