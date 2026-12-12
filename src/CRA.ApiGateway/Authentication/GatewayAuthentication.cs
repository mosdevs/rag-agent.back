using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace CRA.ApiGateway.Authentication;

public sealed class GatewayJwtOptions
{
    public string Issuer { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
    public string KeyId { get; set; } = "current";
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

    public static bool IsValid(GatewayJwtOptions options)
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

internal static class GatewayAuthentication
{
    internal const string QueryTokenKey = "Gateway.QueryAccessToken";

    internal static IServiceCollection AddGatewayAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<GatewayJwtOptions>().Bind(configuration.GetSection("Gateway:Jwt"))
            .Validate(GatewayJwtOptions.IsValid, "Configure Gateway:Jwt with the Auth issuer, audience and RSA public keys.").ValidateOnStart();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<GatewayJwtOptions>>((options, jwt) =>
            {
                options.MapInboundClaims = false;
                options.SaveToken = false;
                options.IncludeErrorDetails = false;
                options.TokenValidationParameters = jwt.Value.ValidationParameters();
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        if (context.Request.IsHttps && context.Request.Path == "/hubs/chat" &&
                            (context.HttpContext.WebSockets.IsWebSocketRequest ||
                             context.Request.Headers.Accept.Any(value => value?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)))
                            context.Token = context.Request.Query["access_token"];
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = context =>
                    {
                        if (!Guid.TryParse(context.Principal?.FindFirst("sub")?.Value, out var id) || id == Guid.Empty)
                            context.Fail("Invalid subject.");
                        else if (context.Request.Query.ContainsKey("access_token") && context.Request.Path == "/hubs/chat" &&
                            context.SecurityToken is Microsoft.IdentityModel.JsonWebTokens.JsonWebToken token)
                            context.HttpContext.Items[QueryTokenKey] = token.EncodedToken;
                        return Task.CompletedTask;
                    }
                };
            });
        services.AddAuthorization();
        return services;
    }
}
