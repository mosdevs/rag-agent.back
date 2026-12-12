using System.Security.Cryptography;
using CRA.ChatService.Application.Interfaces;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace CRA.ChatService.Api.Authentication;

public sealed class ChatJwtOptions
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

    public static bool IsValid(ChatJwtOptions options)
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

internal static class ChatAuthentication
{
    internal static IServiceCollection AddChatAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ChatJwtOptions>().Bind(configuration.GetSection("Chat:Jwt"))
            .Validate(ChatJwtOptions.IsValid, "Configure Chat:Jwt with Auth issuer, audience and RSA public keys.").ValidateOnStart();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<ChatJwtOptions>>((options, jwt) =>
            {
                options.MapInboundClaims = false;
                options.SaveToken = false;
                options.IncludeErrorDetails = false;
                options.TokenValidationParameters = jwt.Value.ValidationParameters();
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        // Query credentials are supported only for WebSockets/SSE on this exact hub path.
                        if (context.Request.Path == "/hubs/chat" &&
                            (context.HttpContext.WebSockets.IsWebSocketRequest ||
                             context.Request.Headers.Accept.Any(value => value?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)))
                            context.Token = context.Request.Query["access_token"];
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = context =>
                    {
                        if (!Guid.TryParse(context.Principal?.FindFirst("sub")?.Value, out var id) || id == Guid.Empty)
                            context.Fail("Invalid subject.");
                        else if (context.SecurityToken is Microsoft.IdentityModel.JsonWebTokens.JsonWebToken token)
                            context.HttpContext.Items[typeof(CallerContext)] = token.EncodedToken;
                        return Task.CompletedTask;
                    }
                };
            });
        services.AddSingleton<IUserIdProvider, SubjectUserIdProvider>();
        services.AddScoped<CallerContext>();
        services.AddScoped<ICallerContext>(provider => provider.GetRequiredService<CallerContext>());
        return services;
    }
}

internal sealed class SubjectUserIdProvider : IUserIdProvider
{
    public string? GetUserId(HubConnectionContext connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.User.FindFirst("sub")?.Value;
    }
}

public sealed class CallerContext : ICallerContext
{
    public string AccessToken { get; set; } = string.Empty;
    public Guid UserId { get; set; }
}
