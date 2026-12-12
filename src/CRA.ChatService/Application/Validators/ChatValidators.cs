using CRA.ChatService.Application.Commands;
using CRA.ChatService.Application.Queries;
using CRA.ChatService.Domain.Entities;
using FluentValidation;

namespace CRA.ChatService.Application.Validators;

public sealed class CreateSessionCommandValidator : AbstractValidator<CreateSessionCommand>
{
    public CreateSessionCommandValidator()
    {
        RuleFor(value => value.UserId).NotEmpty();
        RuleFor(value => value.Title).Must(Session.IsValidTitle).WithMessage("Title must contain 1 to 200 characters and no control characters.");
    }
}

public sealed class RenameSessionCommandValidator : AbstractValidator<RenameSessionCommand>
{
    public RenameSessionCommandValidator()
    {
        RuleFor(value => value.UserId).NotEmpty();
        RuleFor(value => value.SessionId).NotEmpty();
        RuleFor(value => value.Title).Must(Session.IsValidTitle).WithMessage("Title must contain 1 to 200 characters and no control characters.");
    }
}

public sealed class DeleteSessionCommandValidator : AbstractValidator<DeleteSessionCommand>
{
    public DeleteSessionCommandValidator()
    {
        RuleFor(value => value.UserId).NotEmpty();
        RuleFor(value => value.SessionId).NotEmpty();
    }
}

public sealed class SetTypingCommandValidator : AbstractValidator<SetTypingCommand>
{
    public SetTypingCommandValidator()
    {
        RuleFor(value => value.UserId).NotEmpty();
        RuleFor(value => value.SessionId).NotEmpty();
    }
}

public sealed class SendMessageCommandValidator : AbstractValidator<SendMessageCommand>
{
    public SendMessageCommandValidator()
    {
        RuleFor(value => value.UserId).NotEmpty();
        RuleFor(value => value.SessionId).NotEmpty();
        RuleFor(value => value.RequestId).NotEmpty();
        RuleFor(value => value.Content).Must(Message.IsValidContent).WithMessage("Message must contain 1 to 32000 characters without NUL characters.");
        RuleFor(value => value.AttachedFileIds).Must(ids => ids is not null && ids.Count <= 20 &&
            ids.All(id => id != Guid.Empty) && ids.Distinct().Count() == ids.Count)
            .WithMessage("At most 20 distinct file identities are allowed.");
    }
}

public sealed class GetSessionQueryValidator : AbstractValidator<GetSessionQuery>
{
    public GetSessionQueryValidator()
    {
        RuleFor(value => value.UserId).NotEmpty();
        RuleFor(value => value.SessionId).NotEmpty();
    }
}

public sealed class GetSessionsQueryValidator : AbstractValidator<GetSessionsQuery>
{
    public GetSessionsQueryValidator()
    {
        RuleFor(value => value.UserId).NotEmpty();
        RuleFor(value => value.Offset).InclusiveBetween(0, 10_000);
        RuleFor(value => value.Limit).InclusiveBetween(1, 100);
    }
}

public sealed class GetMessagesQueryValidator : AbstractValidator<GetMessagesQuery>
{
    public GetMessagesQueryValidator()
    {
        RuleFor(value => value.UserId).NotEmpty();
        RuleFor(value => value.SessionId).NotEmpty();
        RuleFor(value => value.AfterSequence).GreaterThanOrEqualTo(0);
        RuleFor(value => value.Limit).InclusiveBetween(1, 100);
    }
}

public sealed class SearchMessagesQueryValidator : AbstractValidator<SearchMessagesQuery>
{
    public SearchMessagesQueryValidator()
    {
        RuleFor(value => value.UserId).NotEmpty();
        RuleFor(value => value.Search).Must(search => !string.IsNullOrWhiteSpace(search) && search.Length <= 200)
            .WithMessage("Search must contain 1 to 200 characters.");
        RuleFor(value => value.Offset).InclusiveBetween(0, 10_000);
        RuleFor(value => value.Limit).InclusiveBetween(1, 100);
    }
}
