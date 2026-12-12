using CRA.Shared.Kernel.Domain;

namespace CRA.FileService.Domain.Events;

public sealed record DocumentUploaded(Guid FileId, Guid UserId, string GridFsId, string MimeType) : DomainEvent;
public sealed record DocumentProcessingCompleted(Guid FileId, Guid UserId, string ExtractedTextHash) : DomainEvent;
public sealed record DocumentProcessingFailed(Guid FileId, Guid UserId, string ErrorCode) : DomainEvent;
public sealed record DocumentDeleted(Guid FileId, Guid UserId) : DomainEvent;
