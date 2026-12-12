using CRA.AuthService.Application.Interfaces;
using CRA.AuthService.Infrastructure.Authentication;
using CRA.AuthService.Infrastructure.Messaging;
using CRA.AuthService.Infrastructure.Otp;
using CRA.AuthService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CRA.AuthService.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddAuthInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddDbContext<AuthDbContext>((provider, options) =>
        {
            var connection = provider.GetRequiredService<IConfiguration>().GetConnectionString("AuthDatabase");
            if (string.IsNullOrWhiteSpace(connection))
            {
                throw new InvalidOperationException("ConnectionStrings:AuthDatabase is required.");
            }

            options.UseNpgsql(connection, postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "auth"));
        });
        services.AddOptions<JwtOptions>().Bind(configuration.GetSection(JwtOptions.SectionName))
            .Validate(JwtKeyMaterial.IsValid, "A valid RS256 key, issuer, audience and key identifier are required.")
            .ValidateOnStart();
        services.AddOptions<SecretOptions>().Bind(configuration.GetSection(SecretOptions.SectionName))
            .Validate(options => SecretOptions.IsValidKey(options.PhoneHashKey) && SecretOptions.IsValidKey(options.OtpHashKey),
                "Phone and OTP hash keys must be base64-encoded secrets of at least 32 bytes.")
            .Validate(options => options.PhoneHashKey != options.OtpHashKey, "Use separate phone and OTP hash keys.")
            .ValidateOnStart();
        services.AddOptions<SmsOptions>().Bind(configuration.GetSection(SmsOptions.SectionName))
            .Validate(options => !string.IsNullOrWhiteSpace(options.ApiKey) && options.TemplateId > 0
                && !string.IsNullOrWhiteSpace(options.CodeParameterName)
                && Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps,
                "A valid HTTPS SMS provider URL, API key, template and parameter name are required.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IPhoneHasher, PhoneHasher>();
        services.AddSingleton<IJwtTokenGenerator, JwtTokenGenerator>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<IOtpProvider, OtpProvider>();
        services.AddHttpClient<SmsIrClient>(client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddHostedService<OutboxDispatcher>();
        return services;
    }
}
