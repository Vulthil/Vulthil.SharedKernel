using System.Text.Json;

namespace Vulthil.Messaging;

/// <summary>
/// Mutable view of the messaging options used during composition. Passed to the action
/// of <see cref="IMessagingConfigurator.ConfigureMessagingOptions(System.Action{IMessagingOptionsConfigurator})"/>.
/// </summary>
/// <remarks>
/// The same underlying instance is exposed read-only through <see cref="IMessageConfigurationProvider"/>
/// at runtime, so changes made here are observable by transports, consumers, and filters once
/// <c>AddMessaging</c> returns.
/// </remarks>
public interface IMessagingOptionsConfigurator
{
    /// <summary>
    /// Gets or sets the JSON serializer options used for message serialization and deserialization.
    /// </summary>
    JsonSerializerOptions JsonSerializerOptions { get; set; }

    /// <summary>
    /// Gets or sets the default timeout for request/reply operations. Default is 30 seconds.
    /// </summary>
    TimeSpan DefaultTimeout { get; set; }

    /// <summary>
    /// Gets or sets the name of the shared topic exchange to which a <c>Fault&lt;T&gt;</c> is published by
    /// convention whenever a consumed message fails terminally (after retries are exhausted), using the faulted
    /// message's URN as the routing key. A delivery that carries an explicit <c>FaultAddress</c> is routed
    /// point-to-point to that address instead. Default is <c>"Fault.Exchange"</c>.
    /// </summary>
    string FaultExchangeName { get; set; }

    /// <summary>
    /// Gets the options that control which built-in consume filters are active.
    /// </summary>
    ConsumeFilterOptions ConsumeFilters { get; }

    /// <summary>
    /// Gets or sets a value indicating whether <c>AddMessaging</c> registers the message delivery metrics (the
    /// <c>vulthil.messaging.*</c> counters on the <see cref="MessagingTelemetry.MeterName"/> meter) with OpenTelemetry.
    /// Read once, after the configurator action has run. Default: <see langword="true"/>.
    /// </summary>
    /// <exception cref="NotSupportedException">The value is set on an implementation that does not support it.</exception>
    bool EnableMetrics
    {
        get => true;
        set => throw new NotSupportedException($"This {nameof(IMessagingOptionsConfigurator)} does not support {nameof(EnableMetrics)}.");
    }
}
