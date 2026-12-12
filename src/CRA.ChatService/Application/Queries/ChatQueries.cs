using CRA.ChatService.Application.Contracts;
using CRA.Shared.Kernel.Cqrs;

namespace CRA.ChatService.Application.Queries;

public sealed record GetSessionQuery(Guid UserId, Guid SessionId) : IQuery<SessionResponse>;
public sealed record GetSessionsQuery(Guid UserId, int Offset = 0, int Limit = 20) : IQuery<PageResponse<SessionResponse>>;
public sealed record GetMessagesQuery(Guid UserId, Guid SessionId, long AfterSequence = 0, int Limit = 50)
    : IQuery<MessagesPageResponse>;
public sealed record SearchMessagesQuery(Guid UserId, string Search, int Offset = 0, int Limit = 20)
    : IQuery<PageResponse<MessageResponse>>;
