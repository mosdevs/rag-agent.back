using CRA.ChatService.Application.Contracts;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Domain.Entities;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;

namespace CRA.ChatService.Application.Commands;

public sealed class CreateSessionCommandHandler(ISessionRepository sessions, TimeProvider timeProvider)
    : ICommandHandler<CreateSessionCommand, SessionResponse>
{
    public async Task<Result<SessionResponse>> Handle(CreateSessionCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var session = Session.Create(Guid.NewGuid(), request.UserId, request.Title, timeProvider.GetUtcNow());
        await sessions.CreateAsync(session, cancellationToken).ConfigureAwait(false);
        return Result.Ok(SessionResponse.FromSession(session));
    }
}

public sealed class RenameSessionCommandHandler(ISessionRepository sessions, TimeProvider timeProvider)
    : ICommandHandler<RenameSessionCommand, SessionResponse>
{
    public async Task<Result<SessionResponse>> Handle(RenameSessionCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await sessions.RenameOwnedAsync(request.SessionId, request.UserId, request.Title, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false))
            return Result.Fail<SessionResponse>(Errors.NotFound("Session"));
        var session = await sessions.FindOwnedAsync(request.SessionId, request.UserId, cancellationToken).ConfigureAwait(false);
        return session is null ? Result.Fail<SessionResponse>(Errors.NotFound("Session")) : Result.Ok(SessionResponse.FromSession(session));
    }
}

public sealed class DeleteSessionCommandHandler(ISessionRepository sessions, TimeProvider timeProvider)
    : ICommandHandler<DeleteSessionCommand>
{
    public async Task<Result> Handle(DeleteSessionCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await sessions.DeleteOwnedAsync(request.SessionId, request.UserId, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false)
            ? Result.Ok() : Result.Fail(Errors.NotFound("Session"));
    }
}

public sealed class SetTypingCommandHandler(ISessionRepository sessions, IChatHubContext hub)
    : ICommandHandler<SetTypingCommand>
{
    public async Task<Result> Handle(SetTypingCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await sessions.FindOwnedAsync(request.SessionId, request.UserId, cancellationToken).ConfigureAwait(false) is null)
            return Result.Fail(Errors.NotFound("Session"));
        await hub.TypingAsync(request.SessionId, request.UserId, request.IsTyping, cancellationToken).ConfigureAwait(false);
        return Result.Ok();
    }
}
