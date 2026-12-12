using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace CRA.AuthService.Infrastructure.Authentication;

public sealed class JwtOptions
{
    public const string SectionName = "Auth:Jwt";
    public string Issuer { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
    public string KeyId { get; set; } = string.Empty;
    public string PrivateKeyPem { get; set; } = string.Empty;
    public string PublicKeyPem { get; set; } = string.Empty;
    public Dictionary<string, string> PreviousPublicKeys { get; set; } = [];
}

public sealed class SecretOptions
{
    public const string SectionName = "Auth:Secrets";
    public string PhoneHashKey { get; set; } = string.Empty;
    public string OtpHashKey { get; set; } = string.Empty;

    public static bool IsValidKey(string value)
    {
        try
        {
            return Convert.FromBase64String(value).Length >= 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public static class JwtKeyMaterial
{
    public static RsaSecurityKey CreateSigningKey(JwtOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(options.PrivateKeyPem);
        if (rsa.KeySize < 2048)
        {
            throw new ArgumentException("The JWT RSA key must contain at least 2048 bits.");
        }

        return new RsaSecurityKey(rsa.ExportParameters(true)) { KeyId = options.KeyId };
    }

    public static TokenValidationParameters CreateValidationParameters(JwtOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var current = CreateSigningKey(options);
        var keys = new List<SecurityKey> { PublicKey(options.KeyId,
            string.IsNullOrWhiteSpace(options.PublicKeyPem) ? options.PrivateKeyPem : options.PublicKeyPem) };
        using var expected = RSA.Create(current.Parameters);
        using var configured = RSA.Create(((RsaSecurityKey)keys[0]).Parameters);
        if (!expected.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(configured.ExportSubjectPublicKeyInfo()))
        {
            throw new ArgumentException("JWT signing and validation keys must match.");
        }

        foreach (var (id, pem) in options.PreviousPublicKeys)
        {
            if (string.IsNullOrWhiteSpace(id) || id == options.KeyId)
            {
                throw new ArgumentException("Previous JWT keys require distinct, nonempty identifiers.");
            }

            keys.Add(PublicKey(id, pem));
        }

        return new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = keys,
            ValidateIssuer = true,
            ValidIssuer = options.Issuer,
            ValidateAudience = true,
            ValidAudience = options.Audience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = "sub"
        };
    }

    public static bool IsValid(JwtOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Issuer) || string.IsNullOrWhiteSpace(options.Audience)
            || string.IsNullOrWhiteSpace(options.KeyId))
        {
            return false;
        }

        try
        {
            _ = CreateValidationParameters(options);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    private static RsaSecurityKey PublicKey(string id, string pem)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        if (rsa.KeySize < 2048)
        {
            throw new ArgumentException("JWT validation keys must contain at least 2048 bits.");
        }

        return new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = id };
    }
}
