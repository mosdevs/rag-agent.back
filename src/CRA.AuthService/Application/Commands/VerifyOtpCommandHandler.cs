using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Application.Interfaces;
using CRA.AuthService.Domain.ValueObjects;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;

namespace CRA.AuthService.Application.Commands;

public sealed class VerifyOtpCommandHandler(
    IOtpProvider otpProvider,
    IPhoneHasher phoneHasher,
    IJwtTokenGenerator tokenGenerator,
    IRefreshTokenRepository refreshTokens,
    TimeProvider timeProvider) : ICommandHandler<VerifyOtpCommand, AuthTokensResponse>
{
    public async Task<Result<AuthTokensResponse>> Handle(VerifyOtpCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PhoneNumber.TryCreate(request.PhoneNumber, out var phoneNumber))
        {
            return Result.Fail<AuthTokensResponse>(Errors.Validation(nameof(request.PhoneNumber), "A valid Iranian mobile number is required."));
        }

        var verification = await otpProvider.VerifyAsync(phoneNumber, request.Code, cancellationToken).ConfigureAwait(false);
        if (verification.IsFailed)
        {
            return Result.Fail<AuthTokensResponse>(verification.Errors);
        }

        var now = timeProvider.GetUtcNow();
        var refreshExpiresAt = now.AddDays(30);
        var rawToken = tokenGenerator.CreateRefreshToken();
        var user = await refreshTokens.CreateSessionAsync(phoneNumber, phoneHasher.Hash(phoneNumber),
            tokenGenerator.HashRefreshToken(rawToken), now, refreshExpiresAt, cancellationToken).ConfigureAwait(false);
        var accessToken = tokenGenerator.Generate(user);
        return Result.Ok(new AuthTokensResponse(accessToken.Value, accessToken.ExpiresAt, rawToken,
            refreshExpiresAt, UserProfileResponse.FromUser(user)));
    }
}
