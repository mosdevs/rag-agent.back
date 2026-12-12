using CRA.AuthService.Application.Commands;
using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Application.Interfaces;
using CRA.AuthService.Application.Queries;
using CRA.AuthService.Domain.Entities;
using CRA.AuthService.Domain.ValueObjects;
using CRA.Shared.Kernel.Results;
using FluentResults;
using Moq;
using Xunit;

namespace CRA.AuthService.Tests.Unit;

public sealed class HandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string PhoneHash = new('A', 64);
    private static readonly string TokenHash = new('B', 64);
    private static readonly string OldTokenHash = new('C', 64);
    private static readonly string RawToken = new('r', 64);
    private static readonly string OldRawToken = new('s', 64);

    [Fact]
    public async Task SendOtpNormalizesPhoneAndPropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var otp = new Mock<IOtpProvider>(MockBehavior.Strict);
        otp.Setup(provider => provider.SendAsync(PhoneNumber.Create("+989123456789"), cancellation.Token)).ReturnsAsync(Result.Ok());
        var handler = new SendOtpCommandHandler(otp.Object);

        var result = await handler.Handle(new SendOtpCommand("۰۹۱۲۳۴۵۶۷۸۹"), cancellation.Token).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        otp.VerifyAll();
    }

    [Fact]
    public async Task SendOtpRejectsInvalidPhoneWithoutCallingProvider()
    {
        var otp = new Mock<IOtpProvider>(MockBehavior.Strict);

        var result = await new SendOtpCommandHandler(otp.Object).Handle(new SendOtpCommand("invalid"), CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsFailed);
        Assert.Equal("VALIDATION_ERROR", Assert.Single(result.Errors).Metadata["ErrorCode"]);
        otp.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FailedOtpVerificationCannotCreateSessionOrIssueCredentials()
    {
        var otp = new Mock<IOtpProvider>(MockBehavior.Strict);
        otp.Setup(provider => provider.VerifyAsync(It.IsAny<PhoneNumber>(), "123456", CancellationToken.None))
            .ReturnsAsync(Result.Fail(Errors.Unauthorized("Invalid verification code.")));
        var hasher = new Mock<IPhoneHasher>(MockBehavior.Strict);
        var jwt = new Mock<IJwtTokenGenerator>(MockBehavior.Strict);
        var tokens = new Mock<IRefreshTokenRepository>(MockBehavior.Strict);
        var handler = new VerifyOtpCommandHandler(otp.Object, hasher.Object, jwt.Object, tokens.Object, new FixedTimeProvider(Now));

        var result = await handler.Handle(new VerifyOtpCommand("09123456789", "123456"), CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsFailed);
        Assert.Equal("UNAUTHORIZED", Assert.Single(result.Errors).Metadata["ErrorCode"]);
        hasher.VerifyNoOtherCalls();
        jwt.VerifyNoOtherCalls();
        tokens.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task VerifiedOtpStoresOnlyRefreshHashAndReturnsThirtyDayRefreshCredential()
    {
        using var cancellation = new CancellationTokenSource();
        var phone = PhoneNumber.Create("09123456789");
        var user = User.Register(phone, PhoneHash, Now);
        var otp = new Mock<IOtpProvider>(MockBehavior.Strict);
        otp.Setup(provider => provider.VerifyAsync(phone, "123456", cancellation.Token)).ReturnsAsync(Result.Ok());
        var hasher = new Mock<IPhoneHasher>(MockBehavior.Strict);
        hasher.Setup(provider => provider.Hash(phone)).Returns(PhoneHash);
        var jwt = NewTokenGenerator(user);
        var tokens = new Mock<IRefreshTokenRepository>(MockBehavior.Strict);
        tokens.Setup(repository => repository.CreateSessionAsync(phone, PhoneHash, TokenHash, Now, Now.AddDays(30), cancellation.Token))
            .ReturnsAsync(user);
        var handler = new VerifyOtpCommandHandler(otp.Object, hasher.Object, jwt.Object, tokens.Object, new FixedTimeProvider(Now));

        var result = await handler.Handle(new VerifyOtpCommand("09123456789", "123456"), cancellation.Token).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.Equal(new AuthTokensResponse("signed-access", Now.AddMinutes(15), RawToken, Now.AddDays(30), UserProfileResponse.FromUser(user)), result.Value);
        otp.VerifyAll();
        hasher.VerifyAll();
        tokens.VerifyAll();
        jwt.VerifyAll();
    }

    [Fact]
    public async Task RefreshRotatesUsingHashesAndDoesNotRequireAccessCredential()
    {
        var user = User.Register(PhoneNumber.Create("09123456789"), PhoneHash, Now);
        var jwt = NewTokenGenerator(user);
        jwt.Setup(provider => provider.HashRefreshToken(OldRawToken)).Returns(OldTokenHash);
        var tokens = new Mock<IRefreshTokenRepository>(MockBehavior.Strict);
        tokens.Setup(repository => repository.RotateAsync(OldTokenHash, TokenHash, Now, Now.AddDays(30), CancellationToken.None)).ReturnsAsync(user);

        var result = await new RefreshTokenCommandHandler(jwt.Object, tokens.Object, new FixedTimeProvider(Now))
            .Handle(new RefreshTokenCommand(OldRawToken), CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.Equal(new AuthTokensResponse("signed-access", Now.AddMinutes(15), RawToken, Now.AddDays(30), UserProfileResponse.FromUser(user)), result.Value);
        tokens.VerifyAll();
        jwt.VerifyAll();
    }

    [Fact]
    public async Task RejectedRefreshCannotIssueAccessToken()
    {
        var jwt = new Mock<IJwtTokenGenerator>(MockBehavior.Strict);
        jwt.Setup(provider => provider.CreateRefreshToken()).Returns(RawToken);
        jwt.Setup(provider => provider.HashRefreshToken(RawToken)).Returns(TokenHash);
        jwt.Setup(provider => provider.HashRefreshToken(OldRawToken)).Returns(OldTokenHash);
        var tokens = new Mock<IRefreshTokenRepository>(MockBehavior.Strict);
        tokens.Setup(repository => repository.RotateAsync(OldTokenHash, TokenHash, Now, Now.AddDays(30), CancellationToken.None))
            .ReturnsAsync((User?)null);

        var result = await new RefreshTokenCommandHandler(jwt.Object, tokens.Object, new FixedTimeProvider(Now))
            .Handle(new RefreshTokenCommand(OldRawToken), CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsFailed);
        Assert.Equal("UNAUTHORIZED", Assert.Single(result.Errors).Metadata["ErrorCode"]);
        jwt.Verify(provider => provider.Generate(It.IsAny<User>()), Times.Never);
    }

    [Fact]
    public async Task ProfileReadUsesRequestedIdentityAndReturnsProfileWithoutHashes()
    {
        var user = User.Register(PhoneNumber.Create("09123456789"), PhoneHash, Now);
        var users = new Mock<IUserRepository>(MockBehavior.Strict);
        users.Setup(repository => repository.FindByIdAsync(user.Id, CancellationToken.None)).ReturnsAsync(user);

        var result = await new GetProfileQueryHandler(users.Object).Handle(new GetProfileQuery(user.Id), CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.Equal(UserProfileResponse.FromUser(user), result.Value);
        users.VerifyAll();
    }

    [Fact]
    public async Task ProfileUpdateSavesOnlyRequestedUserWithClockAndValidatedSettings()
    {
        using var cancellation = new CancellationTokenSource();
        var user = User.Register(PhoneNumber.Create("09123456789"), PhoneHash, Now);
        var users = new Mock<IUserRepository>(MockBehavior.Strict);
        users.Setup(repository => repository.FindByIdAsync(user.Id, cancellation.Token)).ReturnsAsync(user);
        users.Setup(repository => repository.UpdateAsync(user, cancellation.Token)).Returns(Task.CompletedTask);
        var command = new UpdateProfileCommand(user.Id, "علی", "https://example.test/avatar.png", "en", "light");

        var result = await new UpdateProfileCommandHandler(users.Object, new FixedTimeProvider(Now.AddMinutes(1))).Handle(command, cancellation.Token).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.Equal(UserProfileResponse.FromUser(user), result.Value);
        Assert.Equal("علی", result.Value.FullName);
        Assert.Equal(new UserSettingsResponse("en", "light"), result.Value.Settings);
        Assert.Equal(Now.AddMinutes(1), result.Value.UpdatedAt);
        Assert.Equal("+989123456789", result.Value.PhoneNumber);
        users.VerifyAll();
    }

    [Fact]
    public async Task MissingUserReturnsNotFoundForReadAndUpdate()
    {
        var userId = Guid.NewGuid();
        var users = new Mock<IUserRepository>(MockBehavior.Strict);
        users.Setup(repository => repository.FindByIdAsync(userId, CancellationToken.None)).ReturnsAsync((User?)null);

        var read = await new GetProfileQueryHandler(users.Object).Handle(new GetProfileQuery(userId), CancellationToken.None).ConfigureAwait(true);
        var update = await new UpdateProfileCommandHandler(users.Object, new FixedTimeProvider(Now))
            .Handle(new UpdateProfileCommand(userId, "Name", null, "fa", "dark"), CancellationToken.None).ConfigureAwait(true);

        Assert.Equal("NOT_FOUND", Assert.Single(read.Errors).Metadata["ErrorCode"]);
        Assert.Equal("NOT_FOUND", Assert.Single(update.Errors).Metadata["ErrorCode"]);
        users.Verify(repository => repository.UpdateAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Mock<IJwtTokenGenerator> NewTokenGenerator(User user)
    {
        var jwt = new Mock<IJwtTokenGenerator>(MockBehavior.Strict);
        jwt.Setup(provider => provider.CreateRefreshToken()).Returns(RawToken);
        jwt.Setup(provider => provider.HashRefreshToken(RawToken)).Returns(TokenHash);
        jwt.Setup(provider => provider.Generate(user)).Returns(new AccessToken("signed-access", Now.AddMinutes(15)));
        return jwt;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
