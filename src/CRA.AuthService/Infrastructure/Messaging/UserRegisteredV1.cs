namespace CRA.AuthService.Infrastructure.Messaging;

/// <summary>A versioned public notification containing only identity and delivery metadata.</summary>
public sealed record UserRegisteredV1(Guid MessageId, Guid UserId, DateTimeOffset OccurredAt,
    Guid CorrelationId, Guid? CausationId)
{
    public int Version { get; init; } = 1;
}
