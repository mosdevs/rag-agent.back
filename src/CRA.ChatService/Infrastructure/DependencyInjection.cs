using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Infrastructure.Messaging;
using CRA.ChatService.Infrastructure.Persistence;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace CRA.ChatService.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddChatInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<ChatMongoOptions>().Bind(configuration.GetSection("ChatMongo"))
            .Validate(options => !string.IsNullOrWhiteSpace(options.ConnectionString) && !string.IsNullOrWhiteSpace(options.DatabaseName),
                "ChatMongo connection and database are required.").ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ChatMongoStore>();
        services.AddScoped<MongoChatRepository>();
        services.AddScoped<ISessionRepository>(provider => provider.GetRequiredService<MongoChatRepository>());
        services.AddScoped<IMessageRepository>(provider => provider.GetRequiredService<MongoChatRepository>());
        services.AddDbContext<ChatDbContext>((provider, options) =>
        {
            var connection = provider.GetRequiredService<IConfiguration>().GetConnectionString("ChatDatabase");
            if (string.IsNullOrWhiteSpace(connection)) throw new InvalidOperationException("ConnectionStrings:ChatDatabase is required.");
            options.UseNpgsql(connection, postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "chat"));
        });
        services.AddScoped<ChatProjectionUpdater>();
        services.AddHostedService<ChatMongoInitializer>();
        services.AddHostedService<ChatOutboxDispatcher>();
        return services;
    }

    public static void ConfigureChatConsumers(IBusRegistrationConfigurator configurator)
    {
        ArgumentNullException.ThrowIfNull(configurator);
        configurator.AddConsumer<ChatProjectionConsumer, ChatProjectionConsumerDefinition>();
    }
}

public sealed class ChatMongoInitializer(ChatMongoStore store) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => store.InitializeAsync(cancellationToken);
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
