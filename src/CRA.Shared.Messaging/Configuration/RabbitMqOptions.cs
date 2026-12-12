namespace CRA.Shared.Messaging.Configuration;

/// <summary>
/// Configuration options for RabbitMQ connection.
/// </summary>
public sealed class RabbitMqOptions
{
    /// <summary>
    /// The configuration section name.
    /// </summary>
    public const string SectionName = "RabbitMq";

    /// <summary>
    /// Gets or sets the RabbitMQ host.
    /// </summary>
    public string Host { get; set; } = "localhost";

    /// <summary>
    /// Gets or sets the RabbitMQ port.
    /// </summary>
    public int Port { get; set; } = 5672;

    /// <summary>
    /// Gets or sets the username.
    /// </summary>
    public string Username { get; set; } = "guest";

    /// <summary>
    /// Gets or sets the password.
    /// </summary>
    public string Password { get; set; } = "guest";

    /// <summary>
    /// Gets or sets the virtual host.
    /// </summary>
    public string VirtualHost { get; set; } = "/";

    /// <summary>
    /// Gets or sets the exchange name.
    /// </summary>
    public string ExchangeName { get; set; } = "cra.events";

    /// <summary>
    /// Gets or sets the exchange type.
    /// </summary>
    public string ExchangeType { get; set; } = "topic";

    /// <summary>
    /// Gets or sets whether the exchange is durable.
    /// </summary>
    public bool Durable { get; set; } = true;

    /// <summary>
    /// Gets or sets the connection timeout in seconds.
    /// </summary>
    public int ConnectionTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Gets or sets the heartbeat interval in seconds.
    /// </summary>
    public int HeartbeatSeconds { get; set; } = 60;

    /// <summary>
    /// Gets or sets the prefetch count for consumers.
    /// </summary>
    public ushort PrefetchCount { get; set; } = 16;

    /// <summary>
    /// Gets or sets whether to enable publisher confirms.
    /// </summary>
    public bool PublisherConfirms { get; set; } = true;

    /// <summary>
    /// Gets or sets the retry policy for transient failures.
    /// </summary>
    public RetryOptions Retry { get; set; } = new();
}

/// <summary>
/// Retry policy options for RabbitMQ operations.
/// </summary>
public sealed class RetryOptions
{
    /// <summary>
    /// Gets or sets the maximum number of retry attempts.
    /// </summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Gets or sets the initial retry interval in seconds.
    /// </summary>
    public int InitialIntervalSeconds { get; set; } = 2;

    /// <summary>
    /// Gets or sets the maximum retry interval in seconds.
    /// </summary>
    public int MaxIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// Gets or sets the backoff multiplier.
    /// </summary>
    public double BackoffMultiplier { get; set; } = 2.0;
}
