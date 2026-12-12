using CRA.AuthService.Infrastructure.Messaging;
using CRA.Shared.Messaging;
using CRA.Shared.Messaging.Configuration;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace CRA.AuthService.Tests.Contracts;

public sealed class RabbitMqPublisherTests
{
    [Fact]
    public async Task Retried_registration_uses_topic_routing_and_stable_transport_identity()
    {
        var notification = new UserRegisteredV1(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
            Guid.NewGuid(), null);
        var routing = new Mock<RoutingKeySendContext>();
        routing.SetupAllProperties();
        var payload = routing.Object;
        var context = new Mock<SendContext<UserRegisteredV1>>();
        context.SetupAllProperties();
        context.Setup(x => x.TryGetPayload(out payload)).Returns(true);
        context.SetupGet(x => x.Headers).Returns(new Mock<SendHeaders>().Object);
        var endpoint = new Mock<ISendEndpoint>(MockBehavior.Strict);
        endpoint.Setup(x => x.Send(notification, It.IsAny<IPipe<SendContext<UserRegisteredV1>>>(), default))
            .Returns<UserRegisteredV1, IPipe<SendContext<UserRegisteredV1>>, CancellationToken>(
                (_, pipe, _) => pipe.Send(context.Object));
        var bus = new Mock<IBus>(MockBehavior.Strict);
        Uri? destination = null;
        bus.Setup(x => x.GetSendEndpoint(It.IsAny<Uri>())).Callback<Uri>(uri => destination = uri)
            .ReturnsAsync(endpoint.Object);
        var publisher = new RabbitMqMessagePublisher(bus.Object, NullLogger<RabbitMqMessagePublisher>.Instance,
            Options.Create(new RabbitMqOptions { ExchangeName = "cra.events" }));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await publisher.PublishAsync(notification, "auth.user.registered").ConfigureAwait(true);
            Assert.Equal(notification.MessageId, context.Object.MessageId);
            Assert.Equal(notification.CorrelationId, context.Object.CorrelationId);
            Assert.Equal("auth.user.registered", routing.Object.RoutingKey);
        }

        Assert.Equal("exchange:cra.events?type=topic&durable=true", destination?.OriginalString);
        endpoint.Verify(x => x.Send(notification, It.IsAny<IPipe<SendContext<UserRegisteredV1>>>(), default), Times.Exactly(2));
    }
}
