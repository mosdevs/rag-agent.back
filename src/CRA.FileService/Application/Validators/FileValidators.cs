using CRA.FileService.Application.Commands;
using CRA.FileService.Application.Contracts;
using CRA.FileService.Application.Queries;
using CRA.FileService.Domain.Entities;
using FluentValidation;

namespace CRA.FileService.Application.Validators;

public sealed class UploadFileCommandValidator : AbstractValidator<UploadFileCommand>
{
    public UploadFileCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.OriginalName).Must(UploadedFile.IsValidName).WithMessage("A valid display filename is required.");
        RuleFor(x => x).Must(x => UploadedFile.IsSupportedFormat(x.OriginalName, x.MimeType))
            .WithMessage("Only matching PDF, DOCX and TXT extensions and MIME types are supported.");
        RuleFor(x => x.Content).Must(x => x is not null && x.CanRead).WithMessage("A readable upload stream is required.");
    }
}

public sealed class DeleteFileCommandValidator : AbstractValidator<DeleteFileCommand>
{
    public DeleteFileCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.FileId).NotEmpty();
    }
}

public sealed class ProcessFileCommandValidator : AbstractValidator<ProcessFileCommand>
{
    public ProcessFileCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.FileId).NotEmpty();
    }
}

public sealed class GetFileQueryValidator : AbstractValidator<GetFileQuery>
{
    public GetFileQueryValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.FileId).NotEmpty();
    }
}

public sealed class GetUserFilesQueryValidator : AbstractValidator<GetUserFilesQuery>
{
    public GetUserFilesQueryValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Offset).InclusiveBetween(0, 10_000);
        RuleFor(x => x.Limit).InclusiveBetween(1, 100);
    }
}

public sealed class DownloadFileQueryValidator : AbstractValidator<DownloadFileQuery>
{
    public DownloadFileQueryValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.FileId).NotEmpty();
    }
}

public sealed class GetExtractedTextQueryValidator : AbstractValidator<GetExtractedTextQuery>
{
    public GetExtractedTextQueryValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.FileId).NotEmpty();
        RuleFor(x => x.Version).GreaterThan(0).LessThan(long.MaxValue);
    }
}

public sealed class FileIngestionAcknowledgmentValidator : AbstractValidator<FileIngestionAcknowledgment>
{
    public FileIngestionAcknowledgmentValidator()
    {
        RuleFor(x => x.MessageId).NotEmpty();
        RuleFor(x => x.FileId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.CorrelationId).NotEmpty();
        RuleFor(x => x.CausationId).Must(id => id is null || id.Value != Guid.Empty)
            .WithMessage("A supplied causation identity must not be empty.");
        RuleFor(x => x.Version).GreaterThan(0).LessThan(long.MaxValue);
        RuleFor(x => x.ContractVersion).Equal(1);
        RuleFor(x => x.ChunkCount).InclusiveBetween(1, 1_000_000);
        RuleFor(x => x.ExtractedTextHash).Must(hash => hash is { Length: 64 } && hash.All(Uri.IsHexDigit))
            .WithMessage("A SHA256 extraction hash is required.");
    }
}

public sealed class AcknowledgeDocumentIngestionCommandValidator : AbstractValidator<AcknowledgeDocumentIngestionCommand>
{
    public AcknowledgeDocumentIngestionCommandValidator()
    {
        RuleFor(x => x.Acknowledgment).NotNull().SetValidator(new FileIngestionAcknowledgmentValidator());
    }
}
