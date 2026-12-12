using System.Threading;
using System.Threading.Tasks;
using MassTransit;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using CRA.Shared.Kernel.Messaging;
using CRA.Shared.Kernel.Domain;
using CRA.Shared.Messaging.Configuration;

namespace CRA.Shared.Messaging;

/// <summary>
/// RabbitMQ implementation of IMessagePublisher using MassTransit.
/// </summary>
public sealed partial class RabbitMqMessagePublisher : IMessagePublisher
{
    private readonly IBus _bus;
    private readonly ILogger<RabbitMqMessagePublisher> _logger;
    private readonly RabbitMqOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="RabbitMqMessagePublisher"/> class.
    /// </summary>
    /// <param name="bus">The MassTransit bus.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="options">The RabbitMQ options.</param>
    public RabbitMqMessagePublisher(
        IBus bus,
        ILogger<RabbitMqMessagePublisher> logger,
        IOptions<RabbitMqOptions> options)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);

        _bus = bus;
        _logger = logger;
        _options = options.Value;
    }

    /// <inheritdoc />
    public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : class
    {
        var routingKey = GetRoutingKey<TEvent>();
        await PublishAsync(@event, routingKey, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task PublishAsync<TEvent>(TEvent @event, string routingKey, CancellationToken cancellationToken = default)
        where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(@event);

        if (string.IsNullOrWhiteSpace(routingKey))
        {
            throw new ArgumentException("Routing key cannot be empty.", nameof(routingKey));
        }

        try
        {
            var eventType = typeof(TEvent).Name;
            PublishingEvent(_logger, eventType, routingKey);

            var exchangeName = Uri.EscapeDataString(_options.ExchangeName);
            var durable = _options.Durable.ToString().ToLowerInvariant();
            var sendEndpoint = await _bus.GetSendEndpoint(new Uri($"exchange:{exchangeName}?type=topic&durable={durable}"))
                .ConfigureAwait(false);

            await sendEndpoint.Send(@event, context =>
            {
                context.SetRoutingKey(routingKey);
                context.MessageId = GetMessageId(@event);
                context.CorrelationId = GetCorrelationId(@event);
                context.Headers.Set("EventType", typeof(TEvent).Name);
                context.Headers.Set("Timestamp", DateTimeOffset.UtcNow);
            }, cancellationToken).ConfigureAwait(false);

            PublishedEvent(_logger, eventType, routingKey);
        }
        catch (Exception ex)
        {
            if (_logger.IsEnabled(LogLevel.Error))
            {
                var failureType = ex.GetType().Name;
                PublishFailed(_logger, typeof(TEvent).Name, routingKey, failureType);
            }
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Publishing event {EventType} with routing key {RoutingKey}")]
    private static partial void PublishingEvent(ILogger logger, string eventType, string routingKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Published event {EventType} with routing key {RoutingKey}")]
    private static partial void PublishedEvent(ILogger logger, string eventType, string routingKey);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to publish event {EventType} with routing key {RoutingKey}; failure type {FailureType}")]
    private static partial void PublishFailed(ILogger logger, string eventType, string routingKey, string failureType);

    private static string GetRoutingKey<TEvent>()
        where TEvent : class
    {
        // Default routing key convention: lowercase event name with dots
        var name = typeof(TEvent).Name;
        // Convert PascalCase to lowercase with dots: UserRegistered -> user.registered
        var routingKey = string.Concat(name.Select((c, i) =>
            i > 0 && char.IsUpper(c) ? "." + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
        return routingKey;
    }

    private static Guid? GetCorrelationId(object @event)
    {
        if (@event is IDomainEvent domainEvent)
        {
            return domainEvent.CorrelationId;
        }

        // Try to get CorrelationId property via reflection
        var property = @event.GetType().GetProperty("CorrelationId");
        if (property?.GetValue(@event) is Guid guid)
        {
            return guid;
        }

        return null;
    }

    private static Guid? GetMessageId(object @event)
    {
        if (@event is IDomainEvent domainEvent)
        {
            return domainEvent.EventId;
        }

        return @event.GetType().GetProperty("MessageId")?.GetValue(@event) is Guid messageId ? messageId : null;
    }
}
