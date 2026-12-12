using CRA.AuthService.Application.Contracts;
using CRA.Shared.Kernel.Cqrs;

namespace CRA.AuthService.Application.Commands;

public sealed record SendOtpCommand(string PhoneNumber) : ICommand;
public sealed record VerifyOtpCommand(string PhoneNumber, string Code) : ICommand<AuthTokensResponse>;
public sealed record RefreshTokenCommand(string RefreshToken) : ICommand<AuthTokensResponse>;
public sealed record UpdateProfileCommand(Guid UserId, string? FullName, string? AvatarUrl, string Locale, string Theme)
    : ICommand<UserProfileResponse>;
