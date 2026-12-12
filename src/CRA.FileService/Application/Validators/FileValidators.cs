using CRA.FileService.Application.Commands;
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
