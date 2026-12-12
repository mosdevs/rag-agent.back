using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Application.Interfaces;
using CRA.AuthService.Domain.Entities;
using CRA.AuthService.Domain.ValueObjects;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace CRA.AuthService.Infrastructure.Authentication;

public sealed class JwtTokenGenerator(IOptions<JwtOptions> options, TimeProvider timeProvider) : IJwtTokenGenerator
{
    public AccessToken Generate(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var now = timeProvider.GetUtcNow();
        var expiresAt = now.AddMinutes(15);
        var settings = options.Value;
        var token = new JwtSecurityToken(settings.Issuer, settings.Audience,
            [new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
                new Claim(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64)],
            now.UtcDateTime, expiresAt.UtcDateTime,
            new SigningCredentials(JwtKeyMaterial.CreateSigningKey(settings), SecurityAlgorithms.RsaSha256));
        return new AccessToken(new JwtSecurityTokenHandler().WriteToken(token), expiresAt);
    }

    public string CreateRefreshToken() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    public string HashRefreshToken(string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }
}

public sealed class PhoneHasher(IOptions<SecretOptions> options) : IPhoneHasher
{
    public string Hash(PhoneNumber phoneNumber)
    {
        ArgumentNullException.ThrowIfNull(phoneNumber);
        return Convert.ToHexString(HMACSHA256.HashData(Convert.FromBase64String(options.Value.PhoneHashKey),
            Encoding.UTF8.GetBytes(phoneNumber.Value)));
    }
}
