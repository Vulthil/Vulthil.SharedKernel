using System.ComponentModel.DataAnnotations;

namespace Vulthil.Messaging.RabbitMq;

/// <summary>
/// RabbitMQ transport tuning options. Bound from the <c>Messaging:RabbitMq</c> configuration section and
/// optionally overridden in code via the <c>configureTransport</c> callback on
/// <see cref="MessagingConfiguratorExtensions.UseRabbitMq"/> (code takes precedence over configuration).
/// </summary>
public sealed class RabbitMqTransportOptions
{
    private const int DefaultPublishChannelPoolSize = 10;

    /// <summary>The configuration section these options bind from.</summary>
    public const string SectionName = "Messaging:RabbitMq";

    /// <summary>
    /// Gets or sets the maximum number of channels the publisher pools for concurrent publishing. Each channel
    /// awaits its own publisher confirm, so a larger pool allows more in-flight publishes at the cost of more
    /// broker channels. The consumers publish the copies for the delayed retry queues on the same channels. Must be at
    /// least 1. Default is 10.
    /// </summary>
    [Range(1, int.MaxValue)]
    public int PublishChannelPoolSize { get; set; } = DefaultPublishChannelPoolSize;

    /// <summary>
    /// Gets or sets a value indicating whether the bus removes the bindings into its queues that the code no longer
    /// declares, such as the binding of a message type that a queue no longer subscribes to. Default is
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// RabbitMQ keeps a binding until something removes it, so without this a queue still receives the messages of a
    /// type that no consumer on it handles any more. The bus rejects those deliveries: they go to the queue's dead-letter
    /// queue when it has one, and are discarded otherwise. The bus reads the live bindings through the
    /// RabbitMQ management HTTP API, so the broker needs the management plugin, and the AMQP user (or the user in
    /// <see cref="ManagementUri"/>) needs the <c>management</c> user tag.
    /// </para>
    /// <para>
    /// The bus checks each of its queues once per <see cref="TopologyCheckInterval"/>. It removes bindings from a
    /// queue only when every consumer of the queue runs the same bindings as this process, so in a rolling deploy the
    /// old and the new version never remove each other's bindings; the old ones go at the first check after the last
    /// old consumer has left. It removes only bindings whose destination is one of its queues or the exchange of the
    /// same name, never the default exchange's binding, and never a queue or an exchange.
    /// </para>
    /// </remarks>
    public bool RemoveStaleBindings { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the bus re-creates a queue, or the exchange of the same name, that exists
    /// with other settings than the code declares, such as a classic queue that the code now declares as a quorum queue,
    /// or a queue exchange of another type. Default is <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// RabbitMQ cannot change the settings of a queue or an exchange, and it refuses a declare with other settings.
    /// Without this, the bus does not start until someone deletes the queue or the exchange by hand. With this, the bus
    /// consumes the queue as it is and re-creates it later. Like <see cref="RemoveStaleBindings"/>, this uses the
    /// RabbitMQ management HTTP API, so the same needs apply. Without a management address, the bus refuses the changed
    /// declare as it does when this is off.
    /// </para>
    /// <para>
    /// The bus checks each of its queues once per <see cref="TopologyCheckInterval"/>. It re-creates a queue only when
    /// every consumer of the queue runs the same settings as this process. One process re-creates a queue at a time. A
    /// holding queue named <c>{queue}.Recreate</c> takes the messages that are published in the meantime, and the bus
    /// moves them into the queue afterwards. Before it deletes the queue, the bus drains it: new messages wait in the
    /// holding queue for up to one minute, until the consumers have handled the messages in the queue. A queue that does
    /// not become idle in that time keeps its settings, and no process drains it again until a back-off ends: 5 minutes,
    /// doubled after each further drain that does not end in time, up to one hour. A queue named
    /// <c>{queue}.Recreate.Backoff</c> holds the back-off, and the broker deletes it one hour after the back-off ends.
    /// It re-creates the exchange only when the retry queue holds no message. A message can arrive twice, and a message
    /// sent straight to the queue at the moment it is gone is returned to its sender as not routed. The bus never
    /// re-creates an exclusive queue, a retry queue, or a dead-letter queue.
    /// </para>
    /// <para>
    /// A message that waits for its delivery time cannot be moved, so the bus neither drains nor re-creates a queue that
    /// holds one until the broker delivers it. One that is published during a re-create waits in the holding queue, and
    /// it can arrive one <see cref="TopologyCheckInterval"/> late.
    /// </para>
    /// <para>
    /// Until the re-create, the queue keeps its old settings. A queue that the code now declares with a single active
    /// consumer, as every partitioned queue is, has none on the broker until then, so several instances consume it and
    /// the order across instances does not hold. The bus logs an error for such a queue at start.
    /// </para>
    /// </remarks>
    public bool RecreateChangedQueues { get; set; }

    /// <summary>
    /// Gets or sets the address of the RabbitMQ management HTTP API that <see cref="RemoveStaleBindings"/> and
    /// <see cref="RecreateChangedQueues"/> use, such
    /// as <c>https://broker.example.com:15671/</c>. Default is <see langword="null"/>: the AMQP host on port 15672, or on
    /// port 15671 when the AMQP connection uses TLS.
    /// </summary>
    /// <remarks>
    /// Set it when the management API is on another host or port, such as a management port that Aspire maps to a
    /// random host port, or a hosted broker that serves the API on port 443. A user name and password in the address
    /// replace the AMQP login for the API. The API calls always use the virtual host of the AMQP connection.
    /// </remarks>
    public Uri? ManagementUri { get; set; }

    /// <summary>
    /// Gets or sets the time between two checks of a queue when <see cref="RemoveStaleBindings"/> or
    /// <see cref="RecreateChangedQueues"/> is on. The first check runs one interval after the bus starts. Must be more
    /// than zero and at most 49 days. Default is one minute.
    /// </summary>
    public TimeSpan TopologyCheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    // The check waits for the interval with a timer, and a timer cannot wait longer than about 49.7 days.
    internal static TimeSpan MaxTopologyCheckInterval { get; } = TimeSpan.FromDays(49);
}
