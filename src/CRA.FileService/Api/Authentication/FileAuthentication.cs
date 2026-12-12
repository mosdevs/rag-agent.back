using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace CRA.FileService.Api.Authentication;

public class FileJwtOptions
{
    public string Issuer { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
    public string KeyId { get; set; } = string.Empty;
    public string PublicKeyPem { get; set; } = string.Empty;
    public Dictionary<string, string> PreviousPublicKeys { get; set; } = [];

    public TokenValidationParameters ValidationParameters()
    {
        var keys = new List<SecurityKey> { PublicKey(KeyId, PublicKeyPem) };
        foreach (var (id, pem) in PreviousPublicKeys)
        {
            if (id == KeyId) throw new ArgumentException("JWT key identifiers must be distinct.");
            keys.Add(PublicKey(id, pem));
        }
        return new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = keys,
            ValidateIssuer = true,
            ValidIssuer = Issuer,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = "sub"
        };
    }

    public static bool IsValid(FileJwtOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Issuer) || string.IsNullOrWhiteSpace(options.Audience)) return false;
        try { _ = options.ValidationParameters(); return true; }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException) { return false; }
    }

    private static RsaSecurityKey PublicKey(string id, string pem)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("JWT key identifier is required.");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        if (rsa.KeySize < 2048) throw new ArgumentException("JWT RSA key must contain at least 2048 bits.");
        return new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = id };
    }
}

internal static class FileAuthentication
{
    internal static IServiceCollection AddFileAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FileJwtOptions>().Bind(configuration.GetSection("File:Jwt"))
            .Validate(FileJwtOptions.IsValid, "Configure File:Jwt with Auth issuer, audience and RSA public keys.").ValidateOnStart();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<FileJwtOptions>>((options, jwt) =>
            {
                options.MapInboundClaims = false;
                options.SaveToken = false;
                options.IncludeErrorDetails = false;
                options.TokenValidationParameters = jwt.Value.ValidationParameters();
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        if (!Guid.TryParse(context.Principal?.FindFirst("sub")?.Value, out var id) || id == Guid.Empty)
                            context.Fail("Invalid subject.");
                        return Task.CompletedTask;
                    }
                };
            });
        services.AddOptions<FileIngestionJwtOptions>().Bind(configuration.GetSection("File:IngestionJwt"))
            .Validate(jwt => string.IsNullOrEmpty(jwt.Issuer) && string.IsNullOrEmpty(jwt.PublicKeyPem) && jwt.AllowedSubjects.Length == 0 ||
                FileJwtOptions.IsValid(jwt) && jwt.AllowedSubjects.Length > 0 &&
                jwt.AllowedSubjects.All(subject => !string.IsNullOrWhiteSpace(subject)) &&
                jwt.Audience != configuration["File:Jwt:Audience"],
                "File:IngestionJwt must be disabled or use valid public keys, explicit subjects and a separate audience.").ValidateOnStart();
        services.AddAuthentication().AddJwtBearer("Ingestion");
        services.AddOptions<JwtBearerOptions>("Ingestion")
            .Configure<IOptions<FileIngestionJwtOptions>>((options, configured) =>
            {
                options.MapInboundClaims = false;
                options.SaveToken = false;
                options.IncludeErrorDetails = false;
                var jwt = configured.Value;
                // No keys means ingestion access is disabled, while user uploads remain available.
                if (FileJwtOptions.IsValid(jwt)) options.TokenValidationParameters = jwt.ValidationParameters();
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        var subject = context.Principal?.FindFirst("sub")?.Value;
                        if (subject is null || !jwt.AllowedSubjects.Contains(subject, StringComparer.Ordinal))
                            context.Fail("Invalid ingestion caller.");
                        return Task.CompletedTask;
                    }
                };
            });
        services.AddAuthorization(options => options.AddPolicy("FileIngestion", policy =>
            policy.AddAuthenticationSchemes("Ingestion").RequireAuthenticatedUser()
                .RequireAssertion(context => context.User.FindAll("scope")
                    .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .Contains("files.extract.read", StringComparer.Ordinal))));
        services.AddAuthorization(options => options.AddPolicy("FileIngestionAcknowledge", policy =>
            policy.AddAuthenticationSchemes("Ingestion").RequireAuthenticatedUser()
                .RequireAssertion(context => context.User.FindAll("scope")
                    .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .Contains("files.ingestion.ack", StringComparer.Ordinal))));
        return services;
    }
}

public sealed class FileIngestionJwtOptions : FileJwtOptions
{
    public string[] AllowedSubjects { get; set; } = [];
}
