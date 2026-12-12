using CRA.FileService.Application.Interfaces;
using CRA.FileService.Tests.Integration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace CRA.FileService.Tests.Api;

public sealed class FileApiFactory(FileFixture fixture) : WebApplicationFactory<Program>
{
    public ScriptedVirusScanner Scanner { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment("Development");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !System.IO.File.Exists(Path.Combine(directory.FullName, "CRA.RagChatbot.sln"))) directory = directory.Parent;
        builder.UseContentRoot(Path.Combine(directory!.FullName, "CRA.FileService", "Api"));
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:FileDatabase"] = fixture.PostgresConnection,
            ["FileStorage:ConnectionString"] = fixture.MongoConnection,
            ["FileStorage:DatabaseName"] = fixture.MongoDatabaseName,
            ["File:Jwt:Issuer"] = FileFixture.Issuer,
            ["File:Jwt:Audience"] = FileFixture.Audience,
            ["File:Jwt:KeyId"] = FileFixture.KeyId,
            ["File:Jwt:PublicKeyPem"] = fixture.PublicKeyPem,
            ["File:IngestionJwt:Issuer"] = FileFixture.Issuer,
            ["File:IngestionJwt:Audience"] = "file-ingestion",
            ["File:IngestionJwt:KeyId"] = FileFixture.KeyId,
            ["File:IngestionJwt:PublicKeyPem"] = fixture.PublicKeyPem,
            ["File:IngestionJwt:AllowedSubjects:0"] = "rag-service",
            ["Logging:LogLevel:Default"] = "None"
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.RemoveAll<IVirusScanner>();
            services.AddSingleton<IVirusScanner>(Scanner);
        });
    }

    public HttpClient CreateHttpsClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });
}

public sealed class ScriptedVirusScanner : IVirusScanner
{
    public VirusScanResult Result { get; set; } = VirusScanResult.Clean;
    public Task<VirusScanResult> ScanAsync(Stream content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Result);
    }
}
