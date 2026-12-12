using MassTransit;
using CRA.ChatService.Infrastructure.Persistence;

namespace CRA.ChatService.Infrastructure.Messaging;

/// <summary>Versioned, content-free notification. Consumers resolve authorized canonical state.</summary>
public sealed record ChatChangedV1(Guid MessageId, Guid SessionId, Guid UserId, Guid? ResourceMessageId,
    string Kind, long Version, DateTimeOffset OccurredAt, Guid CorrelationId, Guid? CausationId, int ContractVersion = 1)
{
    public static ChatChangedV1 FromOutbox(ChatOutboxDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new(document.Id, document.SessionId, document.UserId,
        document.ResourceMessageId, document.Kind, document.Version, new DateTimeOffset(document.OccurredAt, TimeSpan.Zero),
        document.CorrelationId, document.CausationId);
    }
}

public sealed class ChatProjectionConsumer(ChatProjectionUpdater updater) : IConsumer<ChatChangedV1>
{
    public Task Consume(ConsumeContext<ChatChangedV1> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return updater.ApplyAsync(context.Message, context.CancellationToken);
    }
}

public sealed class ChatProjectionConsumerDefinition : ConsumerDefinition<ChatProjectionConsumer>
{
    public ChatProjectionConsumerDefinition()
    {
        EndpointName = "cra-chat-projections-v1";
        ConcurrentMessageLimit = 4;
    }

    protected override void ConfigureConsumer(IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<ChatProjectionConsumer> consumerConfigurator, IRegistrationContext context)
    {
        ArgumentNullException.ThrowIfNull(endpointConfigurator);
        endpointConfigurator.ConfigureConsumeTopology = false;
        if (endpointConfigurator is IRabbitMqReceiveEndpointConfigurator rabbit)
        {
            rabbit.Bind("cra.events", binding =>
            {
                binding.ExchangeType = "topic";
                binding.RoutingKey = "chat.#";
                binding.Durable = true;
            });
        }
    }
}
