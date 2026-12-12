namespace CRA.FileService.Application.Interfaces;

/// <summary>Delivery of an existing durable, versioned notification to the separately hosted RAG service.</summary>
public interface IExternalRagDelivery
{
    bool Enabled { get; }
    Task DeliverAsync(ExternalRagNotification notification, CancellationToken cancellationToken);
}

public enum ExternalRagOperation { Ingest, Delete }

/// <summary>Payload is the persisted V1 notification, without document content or credentials.</summary>
public sealed record ExternalRagNotification(Guid MessageId, ExternalRagOperation Operation, string Payload);
