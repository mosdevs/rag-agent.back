using CRA.Shared.Kernel.Domain;

namespace CRA.ChatService.Domain.Events;

public sealed record SessionCreated(Guid SessionId, Guid UserId) : DomainEvent;
public sealed record MessageSent(Guid MessageId, Guid SessionId, Guid UserId, string Role, long Sequence) : DomainEvent;
public sealed record SessionDeleted(Guid SessionId, Guid UserId) : DomainEvent;
