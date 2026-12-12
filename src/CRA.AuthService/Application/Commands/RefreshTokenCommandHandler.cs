using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Application.Interfaces;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;

namespace CRA.AuthService.Application.Commands;

public sealed class RefreshTokenCommandHandler(
    IJwtTokenGenerator tokenGenerator,
    IRefreshTokenRepository refreshTokens,
    TimeProvider timeProvider) : ICommandHandler<RefreshTokenCommand, AuthTokensResponse>
{
    public async Task<Result<AuthTokensResponse>> Handle(RefreshTokenCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.RefreshToken) || request.RefreshToken.Length is < 32 or > 512)
        {
            return Result.Fail<AuthTokensResponse>(Errors.Unauthorized("Invalid refresh credential."));
        }

        var now = timeProvider.GetUtcNow();
        var refreshExpiresAt = now.AddDays(30);
        var rawToken = tokenGenerator.CreateRefreshToken();
        var user = await refreshTokens.RotateAsync(tokenGenerator.HashRefreshToken(request.RefreshToken),
            tokenGenerator.HashRefreshToken(rawToken), now, refreshExpiresAt, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Fail<AuthTokensResponse>(Errors.Unauthorized("Invalid refresh credential."));
        }

        var accessToken = tokenGenerator.Generate(user);
        return Result.Ok(new AuthTokensResponse(accessToken.Value, accessToken.ExpiresAt, rawToken,
            refreshExpiresAt, UserProfileResponse.FromUser(user)));
    }
}
