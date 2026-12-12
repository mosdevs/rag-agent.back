using CRA.ChatService.Application.Contracts;
using CRA.Shared.Kernel.Cqrs;

namespace CRA.ChatService.Application.Commands;

public sealed record CreateSessionCommand(Guid UserId, string Title) : ICommand<SessionResponse>;
public sealed record RenameSessionCommand(Guid UserId, Guid SessionId, string Title) : ICommand<SessionResponse>;
public sealed record DeleteSessionCommand(Guid UserId, Guid SessionId) : ICommand;
public sealed record SetTypingCommand(Guid UserId, Guid SessionId, bool IsTyping) : ICommand;
public sealed record SendMessageCommand(Guid UserId, Guid SessionId, string Content,
    IReadOnlyList<Guid> AttachedFileIds, Guid RequestId) : ICommand<MessageResponse>;
