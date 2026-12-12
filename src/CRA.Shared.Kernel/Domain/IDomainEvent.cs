using System;

namespace CRA.Shared.Kernel.Domain;

/// <summary>
/// Marker interface for domain events.
/// Domain events represent something that happened in the domain that other parts of the system should be aware of.
/// </summary>
public interface IDomainEvent
{
    /// <summary>
    /// Gets the unique identifier of this event occurrence.
    /// </summary>
    Guid EventId { get; }

    /// <summary>
    /// Gets the timestamp when the event occurred (UTC).
    /// </summary>
    DateTimeOffset OccurredOn { get; }

    /// <summary>
    /// Gets the correlation ID for tracing related events.
    /// </summary>
    Guid CorrelationId { get; }

    /// <summary>
    /// Gets the causation ID linking to the event that caused this event.
    /// </summary>
    Guid? CausationId { get; }
}

/// <summary>
/// Base implementation of a domain event.
/// </summary>
public abstract record DomainEvent : IDomainEvent
{
    /// <inheritdoc />
    public Guid EventId { get; init; } = Guid.NewGuid();

    /// <inheritdoc />
    public DateTimeOffset OccurredOn { get; init; } = DateTimeOffset.UtcNow;

    /// <inheritdoc />
    public Guid CorrelationId { get; init; } = Guid.NewGuid();

    /// <inheritdoc />
    public Guid? CausationId { get; init; }

    protected DomainEvent()
    {
    }

    protected DomainEvent(Guid correlationId, Guid? causationId = null)
    {
        CorrelationId = correlationId;
        CausationId = causationId;
    }
}
