using System.Runtime.CompilerServices;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Infrastructure.Rag;
using CRA.ChatService.Tests.Integration;
using CRA.Shared.Kernel.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace CRA.ChatService.Tests.Api;

public sealed class ChatApiFactory(ChatFixture fixture, PythonRagOptions? python = null) : WebApplicationFactory<Program>
{
    public ScriptedRagClient Rag { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment("Development");
        builder.UseContentRoot(FindApiRoot());
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:ChatDatabase"] = fixture.PostgresConnection,
            ["ConnectionStrings:postgres"] = fixture.PostgresConnection,
            ["ConnectionStrings:mongodb"] = fixture.MongoConnection,
            ["ChatMongo:ConnectionString"] = fixture.MongoConnection,
            ["ChatMongo:DatabaseName"] = fixture.MongoDatabaseName,
            ["Chat:Jwt:Issuer"] = ChatFixture.Issuer,
            ["Chat:Jwt:Audience"] = ChatFixture.Audience,
            ["Chat:Jwt:KeyId"] = ChatFixture.KeyId,
            ["Chat:Jwt:PublicKeyPem"] = fixture.PublicKeyPem,
            ["Chat:Rag:Mode"] = python is null ? "Http" : "Python",
            ["Chat:Rag:Python:PythonExecutable"] = python?.PythonExecutable ?? "/usr/bin/python3",
            ["Chat:Rag:Python:RagRoot"] = python?.RagRoot ?? "/home/mos/Desktop/rag",
            ["Chat:Rag:Python:BridgePath"] = python?.BridgePath ?? Path.Combine(AppContext.BaseDirectory, "RagBridge", "rag_bridge.py"),
            ["Chat:Rag:BaseUrl"] = "https://rag.test.invalid",
            ["Logging:LogLevel:Default"] = "None"
        }));
        builder.ConfigureTestServices(services =>
        {
            // Durable dispatch/projection is exercised directly by storage tests.
            services.RemoveAll<IHostedService>();
            services.RemoveAll<IMessagePublisher>();
            services.AddSingleton<IMessagePublisher, NoopPublisher>();
            if (python is null)
            {
                services.RemoveAll<IRagClient>();
                services.AddScoped<IRagClient>(provider => new CredentialCapturingRag(Rag, provider.GetRequiredService<ICallerContext>()));
            }
        });
    }

    public HttpClient CreateHttpsClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    private static string FindApiRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null)
        {
            if (File.Exists(Path.Combine(folder.FullName, "CRA.RagChatbot.sln")))
                return Path.Combine(folder.FullName, "CRA.ChatService", "Api");
            folder = folder.Parent;
        }
        throw new DirectoryNotFoundException("Cannot locate the Chat API content root.");
    }

    private sealed class NoopPublisher : IMessagePublisher
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : class => Task.CompletedTask;
        public Task PublishAsync<TEvent>(TEvent @event, string routingKey, CancellationToken cancellationToken = default) where TEvent : class => Task.CompletedTask;
    }

    private sealed class CredentialCapturingRag(ScriptedRagClient scripted, ICallerContext caller) : IRagClient
    {
        public IAsyncEnumerable<string> StreamAsync(RagRequest request, CancellationToken cancellationToken)
        {
            scripted.LastAccessToken = caller.AccessToken;
            return scripted.StreamAsync(request, cancellationToken);
        }
    }
}

public sealed class ScriptedRagClient : IRagClient
{
    public RagRequest? LastRequest { get; private set; }
    public string? LastAccessToken { get; set; }
    public bool FailAfterFirstToken { get; set; }

    public async IAsyncEnumerable<string> StreamAsync(RagRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        LastRequest = request;
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        yield return "سلام";
        if (FailAfterFirstToken) throw new HttpRequestException("Upstream private diagnostic must stay private.");
        cancellationToken.ThrowIfCancellationRequested();
        yield return " دنیا";
    }
}
