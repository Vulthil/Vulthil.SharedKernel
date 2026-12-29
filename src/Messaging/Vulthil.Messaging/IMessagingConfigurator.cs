using Microsoft.Extensions.Hosting;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging;

/// <summary>
/// Fluent configurator for registering messaging queues, consumers, and options.
/// </summary>
public interface IMessagingConfigurator
{
    /// <summary>
    /// Gets the host application builder used for service registration during messaging configuration.
    /// </summary>
    IHostApplicationBuilder HostApplicationBuilder { get; }
    /// <summary>
    /// Adds a named queue with consumer and routing configuration.
    /// </summary>
    /// <param name="queueName">The name of the queue.</param>
    /// <param name="queueConfigurationAction">An action to configure the queue's consumers and settings.</param>
    /// <returns>The current configurator instance for chaining.</returns>
    IMessagingConfigurator ConfigureQueue(string queueName, Action<IQueueConfigurator> queueConfigurationAction);

    /// <summary>
    /// Registers a publish definition for messages of type <typeparamref name="TMessage"/>. This allows you to specify exchange and routing configurations for outgoing messages of that type.
    /// For a base class, the settings are also the defaults of every derived message type that has no configuration of
    /// its own, except the exchange and the URN: a derived type takes those from its own name. Configure the base class
    /// before the <see cref="ConfigureQueue"/> calls that use the derived types; a later call does not change them.
    /// </summary>
    /// <typeparam name="TMessage">The type of the message to publish.</typeparam>
    /// <param name="configureMessageAction">An action to configure the message's publish settings.</param>
    /// <returns>The current configurator instance for chaining.</returns>
    IMessagingConfigurator ConfigureMessage<TMessage>(Action<MessageConfiguration<TMessage>> configureMessageAction)
        where TMessage : notnull;

    /// <summary>
    /// Configures global messaging options such as serialization, timeouts, and built-in filters.
    /// </summary>
    /// <param name="action">An action that receives the writable options surface.</param>
    /// <returns>The current configurator instance for chaining.</returns>
    IMessagingConfigurator ConfigureMessagingOptions(Action<IMessagingOptionsConfigurator> action);

    /// <summary>
    /// Registers a closed-generic consume filter. The filter is applied to every delivery whose
    /// message type matches the filter's <c>IConsumeFilter&lt;TMessage&gt;</c> interface.
    /// Multiple filters for the same message type are composed in registration order
    /// (first registered is outermost).
    /// </summary>
    /// <typeparam name="TFilter">The filter implementation. Must implement at least one <c>IConsumeFilter&lt;TMessage&gt;</c>.</typeparam>
    /// <returns>The current configurator instance for chaining.</returns>
    IMessagingConfigurator AddConsumeFilter<TFilter>() where TFilter : class;

    /// <summary>
    /// Registers an open-generic consume filter that applies to every message type. Use this for
    /// cross-cutting filters that do not depend on the typed payload (logging, telemetry, etc.).
    /// </summary>
    /// <param name="openFilterType">An open generic type (e.g. <c>typeof(LoggingFilter&lt;&gt;)</c>) implementing <c>IConsumeFilter&lt;&gt;</c>.</param>
    /// <returns>The current configurator instance for chaining.</returns>
    IMessagingConfigurator AddOpenConsumeFilter(Type openFilterType);

    /// <summary>
    /// Registers a publish/send filter applied to every outgoing publish and send. Multiple filters are composed in
    /// registration order (first registered is outermost). A filter may short-circuit the pipeline by not invoking
    /// <c>next</c> — for example a transactional outbox that captures the message into the database instead of
    /// sending it immediately. The filter is resolved from the caller's scope, so it may depend on scoped services.
    /// </summary>
    /// <typeparam name="TFilter">The filter implementation, which must implement <see cref="IPublishFilter"/>.</typeparam>
    /// <returns>The current configurator instance for chaining.</returns>
    IMessagingConfigurator AddPublishFilter<TFilter>() where TFilter : class, IPublishFilter;

    /// <summary>
    /// Serializes processing of <typeparamref name="TMessage"/> deliveries that share a partition key, so
    /// messages correlated to the same aggregate are handled one at a time and in order, while messages with
    /// different keys process concurrently. A partitioned queue does not use <c>ConcurrencyLimit</c>: its deliveries
    /// are dispatched in order into their lanes, and <c>PrefetchCount</c> bounds how many are in flight.
    /// </summary>
    /// <typeparam name="TMessage">The message type to partition.</typeparam>
    /// <param name="partitionCount">The number of partitions (lanes) to distribute keys across.</param>
    /// <param name="keySelector">
    /// Selects the partition key from a delivery (e.g. <c>ctx =&gt; ctx.CorrelationId</c>). A delivery whose
    /// key is <see langword="null"/> or empty bypasses the partitioner.
    /// </param>
    /// <returns>The current configurator instance for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TMessage"/> is already partitioned with a different partitioner, partition count, or key
    /// selector.
    /// </exception>
    /// <remarks>
    /// A message type has one partition registration, and this overload gives it a partitioner of its own. Repeating the
    /// call with the same <paramref name="partitionCount"/> and the same <paramref name="keySelector"/> (the same method on
    /// the same target, such as one static lambda) changes nothing; any other second registration for
    /// <typeparamref name="TMessage"/>, from any module, throws instead of silently replacing the first and dropping the
    /// ordering it relies on.
    /// </remarks>
    IMessagingConfigurator UsePartitioner<TMessage>(int partitionCount, Func<IMessageContext<TMessage>, string?> keySelector)
        where TMessage : notnull;

    /// <summary>
    /// Serializes processing of <typeparamref name="TMessage"/> deliveries by their <c>CorrelationId</c> —
    /// shorthand for the overload taking an explicit key selector with <c>ctx =&gt; ctx.CorrelationId</c>.
    /// Deliveries with no correlation id bypass the partitioner.
    /// </summary>
    /// <typeparam name="TMessage">The message type to partition.</typeparam>
    /// <param name="partitionCount">The number of partitions (lanes) to distribute keys across.</param>
    /// <returns>The current configurator instance for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TMessage"/> is already partitioned with a different partitioner, partition count, or key
    /// selector.
    /// </exception>
    /// <remarks>
    /// A message type has one partition registration, and this overload gives it a partitioner of its own. Repeating the
    /// call with the same <paramref name="partitionCount"/> changes nothing; any other second registration for
    /// <typeparamref name="TMessage"/>, from any module, throws instead of silently replacing the first, including one
    /// that passes its own <c>CorrelationId</c> key selector.
    /// </remarks>
    IMessagingConfigurator UsePartitioner<TMessage>(int partitionCount)
        where TMessage : notnull;

    /// <summary>
    /// Serializes processing of <typeparamref name="TMessage"/> deliveries that share a partition key using a
    /// caller-supplied <see cref="Partitioner"/>. Share one <see cref="Partitioner"/> across several message
    /// types to serialize messages correlated to the same key regardless of their type (e.g. a saga).
    /// </summary>
    /// <typeparam name="TMessage">The message type to partition.</typeparam>
    /// <param name="partitioner">The partitioner whose lanes serialize same-key processing.</param>
    /// <param name="keySelector">
    /// Selects the partition key from a delivery (e.g. <c>ctx =&gt; ctx.CorrelationId</c>). A delivery whose
    /// key is <see langword="null"/> or empty bypasses the partitioner.
    /// </param>
    /// <returns>The current configurator instance for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TMessage"/> is already partitioned with a different partitioner, partition count, or key
    /// selector.
    /// </exception>
    /// <remarks>
    /// A message type has one partition registration. Repeating the call with the same <paramref name="partitioner"/>
    /// instance and the same <paramref name="keySelector"/> (the same method on the same target, such as one static
    /// lambda) changes nothing; any other second registration for <typeparamref name="TMessage"/>, from any module,
    /// throws instead of silently replacing the first and dropping the ordering it relies on.
    /// </remarks>
    IMessagingConfigurator UsePartitioner<TMessage>(Partitioner partitioner, Func<IMessageContext<TMessage>, string?> keySelector)
        where TMessage : notnull;

    /// <summary>
    /// Serializes processing of <typeparamref name="TMessage"/> deliveries by their <c>CorrelationId</c> using a
    /// caller-supplied <see cref="Partitioner"/> — shorthand for the overload taking an explicit key selector
    /// with <c>ctx =&gt; ctx.CorrelationId</c>. Share one <see cref="Partitioner"/> across several message types
    /// to serialize messages correlated to the same id regardless of their type (e.g. a saga). Deliveries with
    /// no correlation id bypass the partitioner.
    /// </summary>
    /// <typeparam name="TMessage">The message type to partition.</typeparam>
    /// <param name="partitioner">The partitioner whose lanes serialize same-key processing.</param>
    /// <returns>The current configurator instance for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TMessage"/> is already partitioned with a different partitioner, partition count, or key
    /// selector.
    /// </exception>
    /// <remarks>
    /// A message type has one partition registration. Repeating the call with the same <paramref name="partitioner"/>
    /// instance changes nothing; any other second registration for <typeparamref name="TMessage"/>, from any module,
    /// throws instead of silently replacing the first, including one that passes its own <c>CorrelationId</c> key
    /// selector.
    /// </remarks>
    IMessagingConfigurator UsePartitioner<TMessage>(Partitioner partitioner)
        where TMessage : notnull;
}
