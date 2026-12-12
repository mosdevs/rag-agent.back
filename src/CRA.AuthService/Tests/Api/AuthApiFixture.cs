using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Infrastructure.Authentication;
using CRA.AuthService.Infrastructure.Otp;
using CRA.AuthService.Infrastructure.Persistence;
using CRA.Shared.Kernel.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.PostgreSql;
using Xunit;

namespace CRA.AuthService.Tests.Api;

public sealed class AuthApiFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _postgres;
    private string _connection = string.Empty;
    private readonly JwtOptions _jwt;
    private int _phoneSequence = RandomNumberGenerator.GetInt32(100_000, 900_000);

    public AuthApiFixture()
    {
        using var rsa = RSA.Create(2048);
        _jwt = new JwtOptions
        {
            Issuer = "auth-api-tests",
            Audience = "auth-api-test-clients",
            KeyId = "test-key",
            PrivateKeyPem = rsa.ExportRSAPrivateKeyPem(),
            PublicKeyPem = rsa.ExportSubjectPublicKeyInfoPem()
        };
    }

    public async Task InitializeAsync()
    {
        _connection = Environment.GetEnvironmentVariable("AUTH_TEST_DATABASE") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(_connection))
        {
            _postgres = new PostgreSqlBuilder().WithImage("postgres:18.1")
                .WithDatabase("cra_auth_api_tests").WithUsername("cra_test").WithPassword("disposable-test-password")
                .Build();
            await _postgres.StartAsync().ConfigureAwait(false);
            _connection = _postgres.GetConnectionString();
        }

        var options = new DbContextOptionsBuilder<AuthDbContext>().UseNpgsql(_connection,
            postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "auth")).Options;
        var db = new AuthDbContext(options);
        await using var dbScope = db.ConfigureAwait(false);
        await db.Database.MigrateAsync().ConfigureAwait(false);
    }

    public async Task DisposeAsync()
    {
        if (_postgres is not null)
        {
            await _postgres.DisposeAsync().ConfigureAwait(false);
        }
    }

    public AuthApiFactory CreateFactory() => new(_connection, _jwt);

    public string NewPhone() => "+98912" + Interlocked.Increment(ref _phoneSequence).ToString("D7", System.Globalization.CultureInfo.InvariantCulture);

    public string CreateToken(Guid userId, string? issuer = null, string? audience = null,
        bool expired = false, bool wrongKey = false, string? subject = null)
    {
        var now = DateTime.UtcNow;
        var signingKey = JwtKeyMaterial.CreateSigningKey(_jwt);
        if (wrongKey)
        {
            using var otherKey = RSA.Create(2048);
            signingKey = new RsaSecurityKey(otherKey.ExportParameters(true)) { KeyId = _jwt.KeyId };
        }

        var token = new JwtSecurityToken(issuer ?? _jwt.Issuer, audience ?? _jwt.Audience,
            [new Claim("sub", subject ?? userId.ToString())],
            expired ? now.AddMinutes(-20) : now.AddSeconds(-1),
            expired ? now.AddMinutes(-5) : now.AddMinutes(15),
            new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public string CreateWrongAlgorithmToken(Guid userId)
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(_jwt.Issuer, _jwt.Audience, [new Claim("sub", userId.ToString())],
            now.AddSeconds(-1), now.AddMinutes(15),
            new SigningCredentials(new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)) { KeyId = _jwt.KeyId },
                SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

public sealed class AuthApiFactory(string connection, JwtOptions jwt) : WebApplicationFactory<Program>
{
    private readonly CapturingSmsHandler _sms = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment("Development");
        builder.UseContentRoot(FindApiRoot());
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AuthDatabase"] = connection,
            ["Auth:Jwt:Issuer"] = jwt.Issuer,
            ["Auth:Jwt:Audience"] = jwt.Audience,
            ["Auth:Jwt:KeyId"] = jwt.KeyId,
            ["Auth:Jwt:PrivateKeyPem"] = jwt.PrivateKeyPem,
            ["Auth:Jwt:PublicKeyPem"] = jwt.PublicKeyPem,
            ["Auth:Secrets:PhoneHashKey"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("api-test-phone-key-32-bytes-long!!")),
            ["Auth:Secrets:OtpHashKey"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("api-test-otp-key-32-bytes-length!!")),
            ["Auth:Sms:ApiKey"] = "test-api-key",
            ["Auth:Sms:TemplateId"] = "136721",
            ["SMS_IR_API_KEY"] = "test-api-key",
            ["SMS_IR_TEMPLATE_ID"] = "136721",
            ["SMS_IR_BASE_URL"] = "https://sms.test.invalid",
            ["Logging:LogLevel:Default"] = "None"
        }));
        builder.ConfigureTestServices(services =>
        {
            // Broker/outbox delivery is tested separately; this harness exercises the HTTP/authentication path.
            services.RemoveAll<IHostedService>();
            services.RemoveAll<IMessagePublisher>();
            services.AddSingleton<IMessagePublisher, NoopPublisher>();
            services.AddHttpClient<SmsIrClient>().ConfigurePrimaryHttpMessageHandler(() => _sms);
        });
    }

    public HttpClient CreateHttpsClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    public async Task<AuthTokensResponse> LoginAsync(HttpClient client, string phoneNumber)
    {
        ArgumentNullException.ThrowIfNull(client);
        using var sent = await client.PostAsJsonAsync("/api/auth/otp/send", new { phoneNumber }).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        var code = _sms.GetCode(phoneNumber);
        using var verified = await client.PostAsJsonAsync("/api/auth/otp/verify", new { phoneNumber, code }).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        return await verified.Content.ReadFromJsonAsync<AuthTokensResponse>().ConfigureAwait(false)
            ?? throw new InvalidOperationException("The API did not return session credentials.");
    }

    public string GetCode(string phoneNumber) => _sms.GetCode(phoneNumber);

    private static string FindApiRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null)
        {
            if (File.Exists(Path.Combine(folder.FullName, "CRA.RagChatbot.sln")))
            {
                return Path.Combine(folder.FullName, "CRA.AuthService", "Api");
            }

            folder = folder.Parent;
        }

        throw new DirectoryNotFoundException("Cannot locate the Auth API content root.");
    }

    private sealed class NoopPublisher : IMessagePublisher
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : class => Task.CompletedTask;
        public Task PublishAsync<TEvent>(TEvent @event, string routingKey, CancellationToken cancellationToken = default) where TEvent : class => Task.CompletedTask;
    }

    private sealed class CapturingSmsHandler : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, string> _codes = new();

        internal string GetCode(string phoneNumber) => _codes["0" + phoneNumber[3..]];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = json.RootElement;
            var phone = root.GetProperty("mobile").GetString()!;
            var code = root.GetProperty("parameters")[0].GetProperty("value").GetString()!;
            _codes[phone] = code;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { status = 1, data = new { messageId = 1 } })
            };
        }
    }
}
