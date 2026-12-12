using CRA.FileService.Application.Interfaces;
using CRA.FileService.Infrastructure.Extraction;
using CRA.FileService.Infrastructure.Messaging;
using CRA.FileService.Infrastructure.Persistence;
using CRA.FileService.Infrastructure.Processing;
using CRA.FileService.Infrastructure.Rag;
using CRA.FileService.Infrastructure.Scanning;
using CRA.FileService.Infrastructure.Storage;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CRA.FileService.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddFileInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<ExternalRagOptions>().Bind(configuration.GetSection(ExternalRagOptions.SectionName))
            .Validate(ExternalRagOptions.IsValid, "Enabled File:Rag delivery requires an HTTPS root URL, service credential and a bounded timeout.")
            .ValidateOnStart();
        services.AddHttpClient<IExternalRagDelivery, ExternalRagDelivery>(http => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddOptions<FileStorageOptions>().Bind(configuration.GetSection(FileStorageOptions.SectionName))
            .Validate(options => !string.IsNullOrWhiteSpace(options.ConnectionString) && !string.IsNullOrWhiteSpace(options.DatabaseName) &&
                !string.IsNullOrWhiteSpace(options.BucketName), "File storage connection, database and bucket are required.").ValidateOnStart();
        services.AddOptions<ClamAvOptions>().Bind(configuration.GetSection(ClamAvOptions.SectionName))
            .Validate(options => Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) && endpoint.Scheme is "tcp" or "unix" &&
                options.TimeoutSeconds is > 0 and <= 60, "ClamAV endpoint and a bounded timeout are required.").ValidateOnStart();
        services.AddOptions<DocumentExtractionOptions>().Bind(configuration.GetSection(DocumentExtractionOptions.SectionName))
            .Validate(options => options.MaxCharacters is > 0 and <= 4_000_000 && options.MaxPdfPages is > 0 and <= 10_000 &&
                options.MaxArchiveEntries is > 0 and <= 10_000 && options.MaxExpandedBytes is > 0 and <= 200L * 1024 * 1024 &&
                options.MaxCompressionRatio is > 0 and <= 1000 && options.TimeoutSeconds is > 0 and <= 60 &&
                options.MaxWorkerMemoryBytes is >= 64L * 1024 * 1024 and <= 2L * 1024 * 1024 * 1024,
                "Document extraction bounds must be positive and within the supported limits.").ValidateOnStart();
        services.AddDbContext<FileDbContext>((provider, options) =>
        {
            var connection = provider.GetRequiredService<IConfiguration>().GetConnectionString("FileDatabase");
            if (string.IsNullOrWhiteSpace(connection)) throw new InvalidOperationException("ConnectionStrings:FileDatabase is required.");
            options.UseNpgsql(connection, postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "files"));
        });
        services.AddScoped<FileRepository>();
        services.AddScoped<IFileRepository>(provider => provider.GetRequiredService<FileRepository>());
        services.AddSingleton<IFileStorage, GridFsFileStorage>();
        services.AddSingleton<IVirusScanner, ClamAvVirusScanner>();
        services.AddSingleton<ITextExtractor, IsolatedTextExtractor>();
        services.AddSingleton<FileProgressMirror>();
        services.AddHostedService<FileProcessingWorker>();
        services.AddHostedService<FileOutboxDispatcher>();
        return services;
    }

    public static void ConfigureFileConsumers(IBusRegistrationConfigurator configurator)
    {
        ArgumentNullException.ThrowIfNull(configurator);
        configurator.AddConsumer<DocumentIngestedConsumer, DocumentIngestedConsumerDefinition>();
    }
}
