using CRA.Shared.Messaging.Contracts.Files;
using CRA.FileService.Infrastructure.Persistence;
using MassTransit;

namespace CRA.FileService.Infrastructure.Messaging;

public sealed class DocumentIngestedConsumer(FileRepository repository, TimeProvider timeProvider) : IConsumer<DocumentIngestedV1>
{
    public Task Consume(ConsumeContext<DocumentIngestedV1> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return repository.ApplyIngestedAsync(context.Message, timeProvider.GetUtcNow(), context.CancellationToken);
    }
}

public sealed class DocumentIngestedConsumerDefinition : ConsumerDefinition<DocumentIngestedConsumer>
{
    public DocumentIngestedConsumerDefinition()
    {
        EndpointName = "cra-files-ingested-v1";
        ConcurrentMessageLimit = 4;
    }

    protected override void ConfigureConsumer(IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<DocumentIngestedConsumer> consumerConfigurator, IRegistrationContext context)
    {
        ArgumentNullException.ThrowIfNull(endpointConfigurator);
        endpointConfigurator.ConfigureConsumeTopology = false;
        if (endpointConfigurator is IRabbitMqReceiveEndpointConfigurator rabbit)
            rabbit.Bind("cra.events", binding => { binding.ExchangeType = "topic"; binding.Durable = true; binding.RoutingKey = "rag.document.ingested"; });
    }
}
