using CRA.ChatService.Application.Contracts;
using CRA.ChatService.Application.Interfaces;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;

namespace CRA.ChatService.Application.Queries;

public sealed class GetSessionQueryHandler(ISessionRepository sessions) : IQueryHandler<GetSessionQuery, SessionResponse>
{
    public async Task<Result<SessionResponse>> Handle(GetSessionQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var session = await sessions.FindOwnedAsync(request.SessionId, request.UserId, cancellationToken).ConfigureAwait(false);
        return session is null ? Result.Fail<SessionResponse>(Errors.NotFound("Session")) : Result.Ok(SessionResponse.FromSession(session));
    }
}

public sealed class GetSessionsQueryHandler(ISessionRepository sessions) : IQueryHandler<GetSessionsQuery, PageResponse<SessionResponse>>
{
    public async Task<Result<PageResponse<SessionResponse>>> Handle(GetSessionsQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var items = await sessions.ListOwnedAsync(request.UserId, request.Offset, request.Limit, cancellationToken).ConfigureAwait(false);
        return Result.Ok(new PageResponse<SessionResponse>(items.Select(SessionResponse.FromSession).ToArray(), request.Offset, request.Limit));
    }
}

public sealed class GetMessagesQueryHandler(ISessionRepository sessions, IMessageRepository messages)
    : IQueryHandler<GetMessagesQuery, MessagesPageResponse>
{
    public async Task<Result<MessagesPageResponse>> Handle(GetMessagesQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await sessions.FindOwnedAsync(request.SessionId, request.UserId, cancellationToken).ConfigureAwait(false) is null)
            return Result.Fail<MessagesPageResponse>(Errors.NotFound("Session"));
        var items = await messages.ListOwnedAsync(request.SessionId, request.UserId, request.AfterSequence, request.Limit, cancellationToken).ConfigureAwait(false);
        return Result.Ok(new MessagesPageResponse(items.Select(MessageResponse.FromMessage).ToArray(), request.AfterSequence, request.Limit));
    }
}

public sealed class SearchMessagesQueryHandler(IMessageRepository messages) : IQueryHandler<SearchMessagesQuery, PageResponse<MessageResponse>>
{
    public async Task<Result<PageResponse<MessageResponse>>> Handle(SearchMessagesQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var items = await messages.SearchOwnedAsync(request.UserId, request.Search.Trim(), request.Offset, request.Limit, cancellationToken).ConfigureAwait(false);
        return Result.Ok(new PageResponse<MessageResponse>(items.Select(MessageResponse.FromMessage).ToArray(), request.Offset, request.Limit));
    }
}
