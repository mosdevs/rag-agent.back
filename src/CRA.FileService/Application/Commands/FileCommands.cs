using CRA.FileService.Application.Contracts;
using CRA.Shared.Kernel.Cqrs;

namespace CRA.FileService.Application.Commands;

public sealed record UploadFileCommand(Guid UserId, string OriginalName, string MimeType, Stream Content) : ICommand<FileResponse>;
public sealed record DeleteFileCommand(Guid UserId, Guid FileId) : ICommand;
// Only the supervised internal worker issues processing commands; transport callers cannot select arbitrary owners.
public sealed record ProcessFileCommand(Guid UserId, Guid FileId) : ICommand;

// Transport authentication is enforced by the internal API or trusted broker consumer.
public sealed record AcknowledgeDocumentIngestionCommand(FileIngestionAcknowledgment Acknowledgment) : ICommand;
