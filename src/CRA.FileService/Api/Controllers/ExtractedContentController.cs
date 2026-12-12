using CRA.FileService.Api.Middleware;
using CRA.FileService.Application.Queries;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CRA.FileService.Api.Controllers;

[ApiController]
[Authorize(Policy = "FileIngestion")]
[Route("api/files/internal")]
public sealed class ExtractedContentController(ISender sender) : ControllerBase
{
    /// <summary>Streams a versioned extraction to an explicitly authorized RAG service identity.</summary>
    [HttpGet("{id:guid}/extracted")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetExtracted(Guid id, [FromQuery] Guid userId, [FromQuery] long version,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(new GetExtractedTextQuery(userId, id, version), cancellationToken).ConfigureAwait(false);
        if (result.IsFailed) return FileProblemResults.FromFailure(this, result.Errors);
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(result.Value.Content, "text/plain; charset=utf-8");
    }
}
