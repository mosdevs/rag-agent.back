using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using CRA.Shared.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace CRA.ApiGateway.Tests;

[CollectionDefinition(Name)]
public sealed class GatewayCollection : ICollectionFixture<GatewayFixture>
{
    public const string Name = "Gateway integration";
}

public sealed class GatewayFixture : IAsyncLifetime
{
    public const string Issuer = "gateway-tests";
    public const string Audience = "cra-tests";
    private readonly RSA _key = RSA.Create(2048);
    private readonly Dictionary<string, WebApplication> _upstreams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _streamCancellation = new();

    public Dictionary<string, string> Addresses { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<ForwardedRequest> Requests { get; } = new();
    public string? UnreadyService { get; set; }
    public string PublicKeyPem => _key.ExportSubjectPublicKeyInfoPem();

    public async Task InitializeAsync()
    {
        foreach (var service in new[] { "auth", "chat", "files", "rag" })
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            // These listening contract fakes own loopback hosts, independent of copied gateway settings.
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["AllowedHosts"] = "127.0.0.1" });
            builder.Services.AddSharedApi();
            builder.Services.AddHttpClient("downstream");
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            app.UseSharedApi();
            app.UseWebSockets();
            app.Run(context => RespondAsync(context, service));
            await app.StartAsync().ConfigureAwait(true);
            _upstreams.Add(service, app);
            Addresses.Add(service, app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single() + "/");
        }
    }

    public string CreateToken(string scenario = "valid", Guid? userId = null)
    {
        var now = DateTime.UtcNow;
        SecurityKey key = new RsaSecurityKey(_key) { KeyId = "gateway-test-key" };
        var algorithm = SecurityAlgorithms.RsaSha256;
        if (scenario == "signature")
        {
            using var wrong = RSA.Create(2048);
            key = new RsaSecurityKey(wrong.ExportParameters(true)) { KeyId = "gateway-test-key" };
        }
        if (scenario == "algorithm")
        {
            key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
            algorithm = SecurityAlgorithms.HmacSha256;
        }
        var claims = scenario == "missing-subject" ? Array.Empty<Claim>() :
            new[] { new Claim("sub", scenario == "subject" ? "invalid" : (userId ?? Guid.NewGuid()).ToString()) };
        var jwt = new JwtSecurityToken(scenario == "issuer" ? "wrong" : Issuer,
            scenario == "audience" ? "wrong" : Audience, claims,
            scenario == "expired" ? now.AddMinutes(-20) : now.AddSeconds(-1),
            scenario == "expired" ? now.AddMinutes(-5) : now.AddMinutes(15),
            new SigningCredentials(key, algorithm));
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    public Task WaitForStreamCancellationAsync(string streamId, CancellationToken cancellationToken) =>
        _streamCancellation.GetOrAdd(streamId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .Task.WaitAsync(cancellationToken);

    private async Task RespondAsync(HttpContext context, string service)
    {
        if (context.Request.Path == "/ready")
        {
            context.Response.StatusCode = service == UnreadyService ? 503 : 200;
            await context.Response.WriteAsync(service == UnreadyService ? "Unhealthy" : "Healthy", context.RequestAborted)
                .ConfigureAwait(true);
            return;
        }

        var forwarded = new ForwardedRequest(service, context.Request.Method, context.Request.Path,
            context.Request.QueryString.Value ?? string.Empty,
            context.Request.Headers["X-Correlation-ID"].ToString(),
            context.Request.Headers.Authorization.ToString(), context.Request.Headers["traceparent"].ToString());
        Requests.Enqueue(forwarded);

        if (context.Request.Path == "/api/chat/fault")
            throw new InvalidOperationException("private-diagnostic-secret");

        if (context.Request.Path == "/api/chat/outbound")
        {
            var factory = context.RequestServices.GetRequiredService<IHttpClientFactory>();
            using var client = factory.CreateClient("downstream");
            using var response = await client.GetAsync(Addresses["files"] + "api/files", context.RequestAborted).ConfigureAwait(true);
            await context.Response.WriteAsync(await response.Content.ReadAsStringAsync(context.RequestAborted).ConfigureAwait(true),
                context.RequestAborted).ConfigureAwait(true);
            return;
        }

        if (context.Request.Path == "/hubs/chat" && context.WebSockets.IsWebSocketRequest)
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(true);
            var buffer = new byte[1024];
            var received = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted).ConfigureAwait(true);
            await socket.SendAsync(buffer.AsMemory(0, received.Count), received.MessageType, received.EndOfMessage,
                context.RequestAborted).ConfigureAwait(true);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", context.RequestAborted).ConfigureAwait(true);
            return;
        }

        if (context.Request.Path == "/api/rag/ask" && context.Request.Query.TryGetValue("stream", out var stream))
        {
            var completion = _streamCancellation.GetOrAdd(stream.ToString(), _ =>
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("event: token\ndata: سلام\n\n", context.RequestAborted).ConfigureAwait(true);
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(true);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                completion.TrySetResult();
            }
            return;
        }

        await context.Response.WriteAsJsonAsync(forwarded, context.RequestAborted).ConfigureAwait(true);
    }

    public async Task DisposeAsync()
    {
        foreach (var app in _upstreams.Values)
            await app.DisposeAsync().ConfigureAwait(true);
        _key.Dispose();
    }
}

public sealed record ForwardedRequest(string Service, string Method, string Path, string Query,
    string CorrelationId, string Authorization, string TraceParent);

public sealed class GatewayApiFactory(GatewayFixture fixture, IReadOnlyDictionary<string, string?>? overrides = null)
    : WebApplicationFactory<Program>
{
    public string EnvironmentName { get; init; } = "Production";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment(EnvironmentName);
        builder.UseContentRoot(FindGatewayRoot());
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Gateway:Jwt:Issuer"] = GatewayFixture.Issuer,
                ["Gateway:Jwt:Audience"] = GatewayFixture.Audience,
                ["Gateway:Jwt:KeyId"] = "gateway-test-key",
                ["Gateway:Jwt:PublicKeyPem"] = fixture.PublicKeyPem,
                ["Gateway:AllowedOrigins:0"] = "https://frontend.test",
                ["Gateway:RateLimiting:PermitLimit"] = "60",
                ["Gateway:RateLimiting:AnonymousPermitLimit"] = "10",
                ["Gateway:RateLimiting:WindowSeconds"] = "60",
                ["Logging:LogLevel:Default"] = "None",
                ["AllowedHosts"] = "*"
            };
            foreach (var (service, address) in fixture.Addresses)
                settings[$"ReverseProxy:Clusters:{service}:Destinations:d1:Address"] = address;
            if (overrides is not null)
                foreach (var (key, value) in overrides) settings[key] = value;
            configuration.AddInMemoryCollection(settings);
        });
    }

    public HttpClient CreateHttpsClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://gateway.test"),
        AllowAutoRedirect = false
    });

    internal static string FindGatewayRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null)
        {
            if (File.Exists(Path.Combine(folder.FullName, "CRA.RagChatbot.sln")))
                return Path.Combine(folder.FullName, "CRA.ApiGateway");
            folder = folder.Parent;
        }
        throw new DirectoryNotFoundException("Cannot locate the gateway content root.");
    }
}
