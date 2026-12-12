namespace CRA.Shared.Messaging.Contracts.Files;

/// <summary>Versioned notification without uploaded content, names, or storage credentials.</summary>
public sealed record DocumentUploadedV1(Guid MessageId, Guid FileId, Guid UserId, long Version,
    string MimeType, DateTimeOffset OccurredAt, Guid CorrelationId, Guid? CausationId, int ContractVersion = 1);

public sealed record DocumentProcessingCompletedV1(Guid MessageId, Guid FileId, Guid UserId, long Version,
    string ExtractedTextHash, DateTimeOffset OccurredAt, Guid CorrelationId, Guid? CausationId, int ContractVersion = 1);

public sealed record DocumentProcessingFailedV1(Guid MessageId, Guid FileId, Guid UserId, long Version,
    string ErrorCode, DateTimeOffset OccurredAt, Guid CorrelationId, Guid? CausationId, int ContractVersion = 1);

/// <summary>RAG fetches text with its own service credential and checks owner/version at this relative path.</summary>
public sealed record DocumentReadyForIngestionV1(Guid MessageId, Guid FileId, Guid UserId, long Version,
    string SourceType, string ContentPath, string ExtractedTextHash, string ExtractionVersion,
    DateTimeOffset OccurredAt, Guid CorrelationId, Guid? CausationId, int ContractVersion = 1);

public sealed record DocumentDeletedV1(Guid MessageId, Guid FileId, Guid UserId, long Version,
    DateTimeOffset OccurredAt, Guid CorrelationId, Guid? CausationId, int ContractVersion = 1);

/// <summary>Phase 4 producer must echo the extraction version and owner; late acknowledgments cannot revive tombstones.</summary>
public sealed record DocumentIngestedV1(Guid MessageId, Guid FileId, Guid UserId, long Version,
    string ExtractedTextHash, int ChunkCount, DateTimeOffset OccurredAt, Guid CorrelationId,
    Guid? CausationId, int ContractVersion = 1);
