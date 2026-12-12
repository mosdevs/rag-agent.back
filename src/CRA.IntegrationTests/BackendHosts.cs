using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using CRA.AuthService.Api.Controllers;
using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Infrastructure.Otp;
using CRA.ChatService.Api.Controllers;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Infrastructure.Rag;
using CRA.FileService.Api.Controllers;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Infrastructure.Rag;
using CRA.Shared.Kernel.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace CRA.IntegrationTests;

/// <summary>Real entry points and middleware; only SMS, antivirus and broker transport are controlled.</summary>
internal sealed class BackendHosts : IAsyncDisposable
{
    private readonly CapturingSmsHandler _sms = new();
    private readonly BackendFixture _fixture;

    internal BackendHosts(BackendFixture fixture)
    {
        _fixture = fixture;
        Auth = new ServiceFactory<AuthController>("CRA.AuthService", new()
        {
            ["ConnectionStrings:AuthDatabase"] = fixture.AuthConnection,
            ["Auth:Jwt:Issuer"] = fixture.Jwt.Issuer,
            ["Auth:Jwt:Audience"] = fixture.Jwt.Audience,
            ["Auth:Jwt:KeyId"] = fixture.Jwt.KeyId,
            ["Auth:Jwt:PrivateKeyPem"] = fixture.Jwt.PrivateKeyPem,
            ["Auth:Jwt:PublicKeyPem"] = fixture.Jwt.PublicKeyPem,
            ["Auth:Secrets:PhoneHashKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Auth:Secrets:OtpHashKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Auth:Sms:ApiKey"] = "acceptance-only-key",
            ["Auth:Sms:TemplateId"] = "136721",
            ["SMS_IR_API_KEY"] = "acceptance-only-key",
            ["SMS_IR_TEMPLATE_ID"] = "136721",
            ["SMS_IR_BASE_URL"] = "https://sms.test.invalid/"
        }, services => services.AddHttpClient<SmsIrClient>().ConfigurePrimaryHttpMessageHandler(() => _sms));
    }

    internal ServiceFactory<AuthController> Auth { get; }
    internal ServiceFactory<ChatController> Chat { get; private set; } = null!;
    internal ServiceFactory<FilesController> Files { get; private set; } = null!;
    internal ControlledRag Rag { get; private set; } = null!;

    internal async Task StartAsync()
    {
        Rag = await ControlledRag.StartAsync(_fixture).ConfigureAwait(true);
        Files = new ServiceFactory<FilesController>("CRA.FileService", new()
        {
            ["ConnectionStrings:FileDatabase"] = _fixture.FileConnection,
            ["FileStorage:ConnectionString"] = _fixture.MongoConnection,
            ["FileStorage:DatabaseName"] = _fixture.FileDatabase,
            ["File:Jwt:Issuer"] = _fixture.Jwt.Issuer,
            ["File:Jwt:Audience"] = _fixture.Jwt.Audience,
            ["File:Jwt:KeyId"] = _fixture.Jwt.KeyId,
            ["File:Jwt:PublicKeyPem"] = _fixture.Jwt.PublicKeyPem,
            ["File:IngestionJwt:Issuer"] = _fixture.Jwt.Issuer,
            ["File:IngestionJwt:Audience"] = "acceptance-file-ingestion",
            ["File:IngestionJwt:KeyId"] = _fixture.Jwt.KeyId,
            ["File:IngestionJwt:PublicKeyPem"] = _fixture.Jwt.PublicKeyPem,
            ["File:IngestionJwt:AllowedSubjects:0"] = "rag-service",
            ["File:Rag:Enabled"] = "true",
            ["File:Rag:BaseUrl"] = Rag.Origin,
            ["File:Rag:ServiceToken"] = _fixture.ServiceToken("acceptance-rag-ingestion", "rag.ingest")
        }, services =>
        {
            services.RemoveAll<IVirusScanner>();
            services.AddSingleton<IVirusScanner, CleanScanner>();
            services.AddHttpClient<IExternalRagDelivery, ExternalRagDelivery>()
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        });
        Rag.FileClient = Files.CreateHttpsClient();
        Chat = new ServiceFactory<ChatController>("CRA.ChatService", new()
        {
            ["ConnectionStrings:ChatDatabase"] = _fixture.ChatConnection,
            ["ChatMongo:ConnectionString"] = _fixture.MongoConnection,
            ["ChatMongo:DatabaseName"] = _fixture.ChatDatabase,
            ["Chat:Jwt:Issuer"] = _fixture.Jwt.Issuer,
            ["Chat:Jwt:Audience"] = _fixture.Jwt.Audience,
            ["Chat:Jwt:KeyId"] = _fixture.Jwt.KeyId,
            ["Chat:Jwt:PublicKeyPem"] = _fixture.Jwt.PublicKeyPem,
            ["Chat:Rag:Mode"] = "Http",
            ["Chat:Rag:BaseUrl"] = Rag.Origin
        }, services =>
        {
            services.RemoveAll<IRagClient>();
            services.AddHttpClient<IRagClient, RagHttpClient>((provider, client) =>
                client.BaseAddress = new Uri(provider.GetRequiredService<IConfiguration>()["Chat:Rag:BaseUrl"]!))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        });
    }

    internal static string NewPhone() => "+98912" + RandomNumberGenerator.GetInt32(1_000_000, 9_999_999)
        .ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal async Task<AuthTokensResponse> LoginAsync(HttpClient client, string phone)
    {
        using var sent = await client.PostAsJsonAsync("/api/auth/otp/send", new { phoneNumber = phone }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        var code = _sms.Code(phone);
        using var verified = await client.PostAsJsonAsync("/api/auth/otp/verify", new { phoneNumber = phone, code }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        return await verified.Content.ReadFromJsonAsync<AuthTokensResponse>().ConfigureAwait(true)
            ?? throw new InvalidOperationException("Auth did not issue credentials.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Chat is not null) await Chat.DisposeAsync().ConfigureAwait(true);
        if (Rag is not null) await Rag.DisposeAsync().ConfigureAwait(true);
        if (Files is not null) await Files.DisposeAsync().ConfigureAwait(true);
        await Auth.DisposeAsync().ConfigureAwait(true);
    }

    private sealed class CleanScanner : IVirusScanner
    {
        public Task<VirusScanResult> ScanAsync(Stream content, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(VirusScanResult.Clean);
        }
    }

    private sealed class CapturingSmsHandler : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, string> _codes = new();
        internal string Code(string phone) => _codes["0" + phone[3..]];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = body.RootElement;
            _codes[root.GetProperty("mobile").GetString()!] = root.GetProperty("parameters")[0].GetProperty("value").GetString()!;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { status = 1, data = new { messageId = 1 } })
            };
        }
    }
}

internal sealed class ServiceFactory<TEntry>(string service, Dictionary<string, string?> settings,
    Action<IServiceCollection>? configure = null) : WebApplicationFactory<TEntry> where TEntry : class
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CRA.RagChatbot.sln"))) directory = directory.Parent;
        if (directory is null) throw new DirectoryNotFoundException("Cannot locate service content roots.");
        builder.UseContentRoot(Path.Combine(directory.FullName, service, "Api"));
        settings["Logging:LogLevel:Default"] = "None";
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
        builder.ConfigureTestServices(services =>
        {
            // Deterministic tests invoke durable processing/dispatch explicitly, preserving real persistence and transports.
            services.RemoveAll<IHostedService>();
            services.RemoveAll<IMessagePublisher>();
            services.AddSingleton<IMessagePublisher, NoopPublisher>();
            configure?.Invoke(services);
        });
    }

    internal HttpClient CreateHttpsClient(string? token = null)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        if (token is not null) client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private sealed class NoopPublisher : IMessagePublisher
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : class => Task.CompletedTask;
        public Task PublishAsync<TEvent>(TEvent @event, string routingKey, CancellationToken cancellationToken = default) where TEvent : class => Task.CompletedTask;
    }
}
