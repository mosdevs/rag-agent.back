using CRA.AuthService.Application.Commands;
using CRA.AuthService.Application.Queries;
using CRA.AuthService.Domain.Entities;
using CRA.AuthService.Domain.ValueObjects;
using FluentValidation;

namespace CRA.AuthService.Application.Validators;

public sealed class SendOtpCommandValidator : AbstractValidator<SendOtpCommand>
{
    public SendOtpCommandValidator()
    {
        RuleFor(command => command.PhoneNumber).Must(value => PhoneNumber.TryCreate(value, out _))
            .WithMessage("A valid Iranian mobile number is required.");
    }
}

public sealed class VerifyOtpCommandValidator : AbstractValidator<VerifyOtpCommand>
{
    public VerifyOtpCommandValidator()
    {
        RuleFor(command => command.PhoneNumber).Must(value => PhoneNumber.TryCreate(value, out _))
            .WithMessage("A valid Iranian mobile number is required.");
        RuleFor(command => command.Code).NotEmpty().Length(6).Matches("^[0-9]{6}$")
            .WithMessage("A six-digit verification code is required.");
    }
}

public sealed class RefreshTokenCommandValidator : AbstractValidator<RefreshTokenCommand>
{
    public RefreshTokenCommandValidator()
    {
        RuleFor(command => command.RefreshToken).NotEmpty().Length(32, 512)
            .Must(value => value is not null && !value.Any(char.IsWhiteSpace))
            .WithMessage("A valid refresh credential is required.");
    }
}

public sealed class UpdateProfileCommandValidator : AbstractValidator<UpdateProfileCommand>
{
    public UpdateProfileCommandValidator()
    {
        RuleFor(command => command.UserId).NotEmpty();
        RuleFor(command => command.FullName).Must(User.IsValidFullName)
            .WithMessage("Full name must contain at most 200 characters and no control characters.");
        RuleFor(command => command.AvatarUrl).Must(User.IsValidAvatarUrl)
            .WithMessage("Avatar URL must be an absolute HTTPS URL without credentials.");
        RuleFor(command => command.Locale).Must(value => value is "fa" or "en")
            .WithMessage("Locale must be fa or en.");
        RuleFor(command => command.Theme).Must(value => value is "dark" or "light" or "system")
            .WithMessage("Theme must be light, dark or system.");
    }
}

public sealed class GetProfileQueryValidator : AbstractValidator<GetProfileQuery>
{
    public GetProfileQueryValidator() => RuleFor(query => query.UserId).NotEmpty();
}
