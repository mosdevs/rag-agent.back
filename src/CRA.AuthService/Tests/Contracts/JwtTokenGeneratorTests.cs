using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using CRA.AuthService.Domain.Entities;
using CRA.AuthService.Domain.ValueObjects;
using CRA.AuthService.Infrastructure.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace CRA.AuthService.Tests.Contracts;

public sealed class JwtTokenGeneratorTests
{
    [Fact]
    public void AccessTokenIsRs256WithMinimalClaimsAndFifteenMinuteLifetime()
    {
        using var rsa = RSA.Create(2048);
        var now = DateTimeOffset.UtcNow;
        var options = Settings(rsa);
        var generator = new JwtTokenGenerator(Options.Create(options), new FixedTimeProvider(now));
        var user = User.Register(PhoneNumber.Create("09123456789"), new string('A', 64), now);

        var result = generator.Generate(user);
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var principal = handler.ValidateToken(result.Value, JwtKeyMaterial.CreateValidationParameters(options), out var validated);
        var jwt = Assert.IsType<JwtSecurityToken>(validated);

        Assert.Equal(SecurityAlgorithms.RsaSha256, jwt.Header.Alg);
        Assert.Equal(options.KeyId, jwt.Header.Kid);
        Assert.Equal(user.Id.ToString(), principal.FindFirst("sub")?.Value);
        Assert.Null(principal.FindFirst("phone_number"));
        Assert.DoesNotContain(user.PhoneNumber, result.Value, StringComparison.Ordinal);
        Assert.Equal(now.AddMinutes(15), result.ExpiresAt);
        Assert.Equal(TimeSpan.FromMinutes(15), jwt.ValidTo - jwt.ValidFrom);
    }

    [Fact]
    public void PreviousPublicKeyAllowsRotationAndUnknownSignatureIsRejected()
    {
        using var previous = RSA.Create(2048);
        using var current = RSA.Create(2048);
        using var unknown = RSA.Create(2048);
        var previousOptions = Settings(previous);
        previousOptions.KeyId = "previous";
        var currentOptions = Settings(current);
        currentOptions.PreviousPublicKeys.Add("previous", previous.ExportRSAPublicKeyPem());
        var user = User.Register(PhoneNumber.Create("09123456789"), new string('A', 64), DateTimeOffset.UtcNow);
        var previousToken = new JwtTokenGenerator(Options.Create(previousOptions), TimeProvider.System).Generate(user);
        var unknownToken = new JwtTokenGenerator(Options.Create(Settings(unknown)), TimeProvider.System).Generate(user);
        var handler = new JwtSecurityTokenHandler();

        handler.ValidateToken(previousToken.Value, JwtKeyMaterial.CreateValidationParameters(currentOptions), out _);
        Assert.ThrowsAny<SecurityTokenException>(() => handler.ValidateToken(unknownToken.Value,
            JwtKeyMaterial.CreateValidationParameters(currentOptions), out _));
    }

    [Fact]
    public void WrongAudienceAndExpiredTokenAreRejected()
    {
        using var rsa = RSA.Create(2048);
        var options = Settings(rsa);
        var user = User.Register(PhoneNumber.Create("09123456789"), new string('A', 64), DateTimeOffset.UtcNow);
        var generator = new JwtTokenGenerator(Options.Create(options), TimeProvider.System);
        var token = generator.Generate(user);
        var validation = JwtKeyMaterial.CreateValidationParameters(options);
        validation.ValidAudience = "other-service";
        var handler = new JwtSecurityTokenHandler();
        Assert.Throws<SecurityTokenInvalidAudienceException>(() => handler.ValidateToken(token.Value, validation, out _));

        var expired = new JwtTokenGenerator(Options.Create(options), new FixedTimeProvider(DateTimeOffset.UtcNow.AddHours(-1)))
            .Generate(user);
        Assert.Throws<SecurityTokenExpiredException>(() =>
            handler.ValidateToken(expired.Value, JwtKeyMaterial.CreateValidationParameters(options), out _));
    }

    [Fact]
    public void RefreshCredentialsContainSufficientRandomnessAndOnlyHashIsStored()
    {
        using var rsa = RSA.Create(2048);
        var generator = new JwtTokenGenerator(Options.Create(Settings(rsa)), TimeProvider.System);
        var first = generator.CreateRefreshToken();
        var second = generator.CreateRefreshToken();

        Assert.Equal(32, Base64UrlEncoder.DecodeBytes(first).Length);
        Assert.NotEqual(first, second);
        Assert.Equal(64, generator.HashRefreshToken(first).Length);
        Assert.NotEqual(first, generator.HashRefreshToken(first));
        Assert.NotEqual(generator.HashRefreshToken(first), generator.HashRefreshToken(second));
    }

    [Fact]
    public void MismatchedKeyPairFailsStartupValidation()
    {
        using var signing = RSA.Create(2048);
        using var different = RSA.Create(2048);
        var options = Settings(signing);
        options.PublicKeyPem = different.ExportRSAPublicKeyPem();

        Assert.False(JwtKeyMaterial.IsValid(options));
    }

    [Fact]
    public void SignedTokenUsingUnapprovedAlgorithmIsRejected()
    {
        using var rsa = RSA.Create(2048);
        var options = Settings(rsa);
        var token = new JwtSecurityToken(options.Issuer, options.Audience, notBefore: DateTime.UtcNow,
            expires: DateTime.UtcNow.AddMinutes(15), signingCredentials: new SigningCredentials(
                JwtKeyMaterial.CreateSigningKey(options), SecurityAlgorithms.RsaSha384));
        var handler = new JwtSecurityTokenHandler();

        Assert.ThrowsAny<SecurityTokenException>(() => handler.ValidateToken(handler.WriteToken(token),
            JwtKeyMaterial.CreateValidationParameters(options), out _));
    }

    private static JwtOptions Settings(RSA rsa) => new()
    {
        Issuer = "https://auth.test",
        Audience = "cra-services",
        KeyId = "current",
        PrivateKeyPem = rsa.ExportRSAPrivateKeyPem(),
        PublicKeyPem = rsa.ExportRSAPublicKeyPem()
    };

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
