using CRA.ChatService.Api.Contracts;
using CRA.ChatService.Api.Middleware;
using CRA.ChatService.Application.Commands;
using CRA.ChatService.Application.Contracts;
using CRA.ChatService.Application.Queries;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CRA.ChatService.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/chat")]
public sealed class ChatController(ISender sender) : ControllerBase
{
    private Guid UserId => Guid.Parse(User.FindFirst("sub")?.Value ?? throw new InvalidOperationException("Missing subject."));

    /// <summary>Creates a private session.</summary>
    [HttpPost("sessions")]
    [ProducesResponseType<SessionResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateSession(SessionTitleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await sender.Send(new CreateSessionCommand(UserId, request.Title), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? CreatedAtAction(nameof(GetSession), new { id = result.Value.Id }, result.Value)
            : ChatProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Lists the current user's sessions in descending creation order.</summary>
    [HttpGet("sessions")]
    [ProducesResponseType<PageResponse<SessionResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSessions(CancellationToken cancellationToken, int offset = 0, int limit = 20)
    {
        var result = await sender.Send(new GetSessionsQuery(UserId, offset, limit), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : ChatProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Returns an owned session; foreign and missing identifiers both return 404.</summary>
    [HttpGet("sessions/{id:guid}")]
    [ProducesResponseType<SessionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSession(Guid id, CancellationToken cancellationToken)
    {
        var result = await sender.Send(new GetSessionQuery(UserId, id), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : ChatProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Renames an owned session.</summary>
    [HttpPut("sessions/{id:guid}")]
    [ProducesResponseType<SessionResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RenameSession(Guid id, SessionTitleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await sender.Send(new RenameSessionCommand(UserId, id, request.Title), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : ChatProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Deletes a session and its history, retaining an internal tombstone.</summary>
    [HttpDelete("sessions/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> DeleteSession(Guid id, CancellationToken cancellationToken)
    {
        var result = await sender.Send(new DeleteSessionCommand(UserId, id), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? NoContent() : ChatProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Lists committed messages after a monotonic sequence cursor.</summary>
    [HttpGet("sessions/{id:guid}/messages")]
    [ProducesResponseType<MessagesPageResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMessages(Guid id, CancellationToken cancellationToken, long afterSequence = 0, int limit = 50)
    {
        var result = await sender.Send(new GetMessagesQuery(UserId, id, afterSequence, limit), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : ChatProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Searches only the authenticated user's active history using literal text.</summary>
    [HttpGet("messages/search")]
    [ProducesResponseType<PageResponse<MessageResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SearchMessages([FromQuery] string search, CancellationToken cancellationToken,
        int offset = 0, int limit = 20)
    {
        var result = await sender.Send(new SearchMessagesQuery(UserId, search, offset, limit), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : ChatProblemResults.FromFailure(this, result.Errors);
    }
}
