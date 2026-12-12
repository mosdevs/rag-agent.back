using CRA.Shared.Kernel.Domain;

namespace CRA.AuthService.Domain.Events;

public sealed record UserRegistered(Guid UserId) : DomainEvent;
