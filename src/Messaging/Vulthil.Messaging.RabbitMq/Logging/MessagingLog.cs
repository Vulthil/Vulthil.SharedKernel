using Microsoft.Extensions.Logging;

namespace Vulthil.Messaging.RabbitMq.Logging;

internal static partial class MessagingLog
{
    private static readonly Func<ILogger, string, string, string, IDisposable?> DeliveryScope =
        LoggerMessage.DefineScope<string, string, string>("Queue '{Queue}' (routingKey='{RoutingKey}', type='{MessageType}')");

    /// <summary>
    /// Opens the logging scope of one delivery, so every entry logged while the delivery is dispatched — including
    /// the <c>DeliveryDispatcher</c>'s consumer failures and retries — carries the queue, the routing key and the
    /// message type.
    /// </summary>
    public static IDisposable? BeginDelivery(ILogger logger, string queue, string routingKey, string messageType)
        => DeliveryScope(logger, queue, routingKey, messageType);

    [LoggerMessage(EventId = 1000, Level = LogLevel.Information,
        Message = "RabbitMQ bus starting: declaring topology for {QueueCount} queue(s)")]
    public static partial void BusStarting(ILogger logger, int queueCount);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Information,
        Message = "RabbitMQ bus started")]
    public static partial void BusStarted(ILogger logger);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Debug,
        Message = "Declared queue '{Queue}' with {RegistrationCount} consumer registration(s)")]
    public static partial void QueueDeclared(ILogger logger, string queue, int registrationCount);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Information,
        Message = "RabbitMQ bus stopped consuming")]
    public static partial void BusStopped(ILogger logger);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Warning,
        Message = "Queue '{Queue}' has a PrefetchCount ({PrefetchCount}) lower than its ConcurrencyLimit ({ConcurrencyLimit}). A channel runs no more handlers at the same time than it has unacknowledged deliveries, so some handler slots stay empty: set PrefetchCount to at least ConcurrencyLimit.")]
    public static partial void PrefetchBelowConcurrencyLimit(ILogger logger, string queue, ushort prefetchCount, ushort concurrencyLimit);

    [LoggerMessage(EventId = 1100, Level = LogLevel.Debug,
        Message = "Consumer worker started: queue='{Queue}', channel={ChannelIndex}, prefetch={Prefetch}, concurrency={Concurrency}")]
    public static partial void WorkerStarted(ILogger logger, string queue, int channelIndex, ushort prefetch, ushort concurrency);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Warning,
        Message = "Received message with no execution plan: queue='{Queue}', type='{MessageType}', routingKey='{RoutingKey}'. Nacking without requeue.")]
    public static partial void NoExecutionPlan(ILogger logger, string queue, string messageType, string routingKey);

    [LoggerMessage(EventId = 1102, Level = LogLevel.Error,
        Message = "Poison message on queue '{Queue}' (type='{MessageType}', routingKey='{RoutingKey}'): payload could not be deserialized. Nacking without requeue.")]
    public static partial void PoisonMessage(ILogger logger, Exception exception, string queue, string messageType, string routingKey);

    [LoggerMessage(EventId = 1103, Level = LogLevel.Error,
        Message = "Delivery on queue '{Queue}' (type='{MessageType}', routingKey='{RoutingKey}') could not be processed. Nacking without requeue.")]
    public static partial void UnprocessableDelivery(ILogger logger, Exception exception, string queue, string messageType, string routingKey);

    [LoggerMessage(EventId = 1106, Level = LogLevel.Error,
        Message = "Failed to publish fault to exchange '{FaultExchange}' (routingKey='{RoutingKey}'). Original exception preserved.")]
    public static partial void FaultPublishFailed(ILogger logger, Exception exception, string faultExchange, string routingKey);

    [LoggerMessage(EventId = 1107, Level = LogLevel.Warning,
        Message = "Retry re-delivery on queue '{Queue}' lists handler identities that are no longer registered: {MissingHandlers}. They will not be re-dispatched.")]
    public static partial void RetryHandlersMissing(ILogger logger, string queue, string missingHandlers);

    [LoggerMessage(EventId = 1108, Level = LogLevel.Warning,
        Message = "Retry policy on queue '{Queue}' ignores exception type '{TypeName}', which cannot be resolved to a CLR type; matching exceptions WILL be retried. Use the assembly-qualified type name.")]
    public static partial void IgnoredExceptionUnresolvable(ILogger logger, string queue, string typeName);

    [LoggerMessage(EventId = 1109, Level = LogLevel.Warning,
        Message = "Consumer worker stopping: queue='{Queue}', channel={ChannelIndex} still has {InFlightCount} delivery(ies) in flight at the stop deadline. Their handlers are canceled, and the channel closes after the last one; a delivery left unsettled is delivered again.")]
    public static partial void StopDeadlineReached(ILogger logger, string queue, int channelIndex, int inFlightCount);

    [LoggerMessage(EventId = 1110, Level = LogLevel.Warning,
        Message = "Consumer worker stopping: closing the channel of queue='{Queue}', channel={ChannelIndex} failed.")]
    public static partial void ChannelCloseFailed(ILogger logger, Exception exception, string queue, int channelIndex);

    [LoggerMessage(EventId = 1111, Level = LogLevel.Warning,
        Message = "The broker canceled the consumer of queue='{Queue}', channel={ChannelIndex}, for example because the queue was deleted. Declaring the queue again and consuming again; a message published while the queue did not exist is lost.")]
    public static partial void ConsumerCanceledByBroker(ILogger logger, string queue, int channelIndex);

    [LoggerMessage(EventId = 1112, Level = LogLevel.Information,
        Message = "Consuming queue='{Queue}', channel={ChannelIndex} again after the broker canceled the consumer.")]
    public static partial void ConsumerResumed(ILogger logger, string queue, int channelIndex);

    [LoggerMessage(EventId = 1113, Level = LogLevel.Warning,
        Message = "Declaring and consuming queue='{Queue}' again on channel={ChannelIndex} failed; retrying in {RetryDelaySeconds}s.")]
    public static partial void ConsumerResumeFailed(ILogger logger, Exception exception, string queue, int channelIndex, double retryDelaySeconds);

    [LoggerMessage(EventId = 1114, Level = LogLevel.Error,
        Message = "Consuming queue='{Queue}' again on channel={ChannelIndex} waits: the channel is closed ({Reason}). The client opens the channel again only after a connection recovery, and the channel consumes nothing until then. The bus health check reports Unhealthy until the channel is open again; restart the process if this channel does not consume again.")]
    public static partial void ConsumerResumeWaitsForChannel(ILogger logger, string queue, int channelIndex, string? reason);

    [LoggerMessage(EventId = 1115, Level = LogLevel.Warning,
        Message = "Queue '{Queue}' delivered a message {EarlySeconds:F0}s before its delivery time; the message is processed now. Only a quorum queue holds a message until its delivery time, and only when every node of the cluster runs RabbitMQ 4.4 or later. This warning is logged once for channel={ChannelIndex}.")]
    public static partial void DeliveredBeforeDeliveryTime(ILogger logger, string queue, double earlySeconds, int channelIndex);

    [LoggerMessage(EventId = 1116, Level = LogLevel.Error,
        Message = "The broker did not store the retry copy of a message on queue '{Queue}' (type='{MessageType}', routingKey='{RoutingKey}') in the queue's retry queue. Nacking without requeue, so the message goes to the dead-letter queue before its retries are used up.")]
    public static partial void RetryCopyDeadLettered(ILogger logger, Exception exception, string queue, string messageType, string routingKey);

    [LoggerMessage(EventId = 1117, Level = LogLevel.Error,
        Message = "The broker did not store the retry copy of a message on queue '{Queue}' (type='{MessageType}', routingKey='{RoutingKey}') in the queue's retry queue. The queue has no dead-letter queue, so the message keeps its consumer slot and is retried in this process.")]
    public static partial void RetryCopyRetriedInProcess(ILogger logger, Exception exception, string queue, string messageType, string routingKey);

    [LoggerMessage(EventId = 1200, Level = LogLevel.Debug,
        Message = "Publishing {MessageType} to exchange '{Exchange}' (routingKey='{RoutingKey}', messageId='{MessageId}')")]
    public static partial void Publishing(ILogger logger, string messageType, string exchange, string routingKey, string messageId);

    [LoggerMessage(EventId = 1201, Level = LogLevel.Debug,
        Message = "Declared exchange '{Exchange}' of type {ExchangeType}")]
    public static partial void ExchangeDeclared(ILogger logger, string exchange, MessagingExchangeType exchangeType);

    [LoggerMessage(EventId = 1202, Level = LogLevel.Debug,
        Message = "Sending {MessageType} to queue '{Queue}' (messageId='{MessageId}', correlationId='{CorrelationId}')")]
    public static partial void Sending(ILogger logger, string messageType, string queue, string messageId, string correlationId);

    [LoggerMessage(EventId = 1300, Level = LogLevel.Debug,
        Message = "Sending request {RequestType} (correlationId='{CorrelationId}', timeout={TimeoutSeconds}s)")]
    public static partial void RequestSending(ILogger logger, string requestType, string correlationId, double timeoutSeconds);

    [LoggerMessage(EventId = 1301, Level = LogLevel.Debug,
        Message = "Request {RequestType} completed (correlationId='{CorrelationId}', success={Success})")]
    public static partial void RequestCompleted(ILogger logger, string requestType, string correlationId, bool success);

    [LoggerMessage(EventId = 1302, Level = LogLevel.Warning,
        Message = "Request {RequestType} timed out after {TimeoutSeconds}s (correlationId='{CorrelationId}')")]
    public static partial void RequestTimedOut(ILogger logger, string requestType, string correlationId, double timeoutSeconds);

    [LoggerMessage(EventId = 1400, Level = LogLevel.Debug,
        Message = "Response listener started: replyTo='{ReplyQueue}'")]
    public static partial void ResponseListenerStarted(ILogger logger, string replyQueue);

    [LoggerMessage(EventId = 1401, Level = LogLevel.Warning,
        Message = "Received response with no matching waiter (correlationId='{CorrelationId}')")]
    public static partial void ResponseWaiterNotFound(ILogger logger, string correlationId);

    [LoggerMessage(EventId = 1500, Level = LogLevel.Information,
        Message = "Removed stale binding into queue '{Queue}': exchange '{Source}' to {DestinationType} '{Destination}' (routingKey='{RoutingKey}')")]
    public static partial void StaleBindingRemoved(ILogger logger, string queue, string source, string destinationType, string destination, string routingKey);

    [LoggerMessage(EventId = 1501, Level = LogLevel.Debug,
        Message = "Topology check of queue '{Queue}' changed nothing: the management API does not list every consumer of the queue yet, or not every consumer runs the same topology as this process.")]
    public static partial void TopologyCheckSkipped(ILogger logger, string queue);

    [LoggerMessage(EventId = 1502, Level = LogLevel.Warning,
        Message = "Topology check of queue '{Queue}' failed; it runs again after the next interval.")]
    public static partial void TopologyCheckFailed(ILogger logger, Exception exception, string queue);

    [LoggerMessage(EventId = 1503, Level = LogLevel.Warning,
        Message = "The RabbitMQ management API shows no consumer details for queue '{Queue}' (the broker may not collect statistics), so the topology check changes nothing for it.")]
    public static partial void ConsumerDetailsUnavailable(ILogger logger, string queue);

    [LoggerMessage(EventId = 1504, Level = LogLevel.Error,
        Message = "Stale binding removal and the re-create of changed queues are off for this start: the RabbitMQ management API address is unknown.")]
    public static partial void ManagementEndpointUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1505, Level = LogLevel.Warning,
        Message = "Exchange '{Queue}' exists with other settings than this process declares; the bus uses it as it is until the topology check re-creates it.")]
    public static partial void ExchangeUsedAsIs(ILogger logger, string queue);

    [LoggerMessage(EventId = 1506, Level = LogLevel.Warning,
        Message = "Queue '{Queue}' exists with other settings than this process declares; the bus consumes it as it is until the topology check re-creates it.")]
    public static partial void QueueConsumedAsIs(ILogger logger, string queue);

    [LoggerMessage(EventId = 1507, Level = LogLevel.Debug,
        Message = "Queue '{Queue}' is not re-created at this check: another process re-creates it.")]
    public static partial void QueueRecreateLockHeld(ILogger logger, string queue);

    [LoggerMessage(EventId = 1508, Level = LogLevel.Debug,
        Message = "Queue '{Queue}' is not re-created at this check: it holds messages, or its consumers handle some.")]
    public static partial void QueueRecreateWaiting(ILogger logger, string queue);

    [LoggerMessage(EventId = 1509, Level = LogLevel.Information,
        Message = "Re-created exchange '{Queue}' with the settings that this process declares.")]
    public static partial void ExchangeRecreated(ILogger logger, string queue);

    [LoggerMessage(EventId = 1510, Level = LogLevel.Information,
        Message = "Re-created queue '{Queue}' with the settings that this process declares.")]
    public static partial void QueueRecreated(ILogger logger, string queue);

    [LoggerMessage(EventId = 1511, Level = LogLevel.Information,
        Message = "Moved {MessageCount} messages from the holding queue into queue '{Queue}'.")]
    public static partial void HeldMessagesMoved(ILogger logger, string queue, int messageCount);

    [LoggerMessage(EventId = 1512, Level = LogLevel.Warning,
        Message = "The re-create lock of queue '{Queue}' was not released; the broker releases it when the connection closes.")]
    public static partial void QueueRecreateLockReleaseFailed(ILogger logger, Exception exception, string queue);

    [LoggerMessage(EventId = 1513, Level = LogLevel.Error,
        Message = "The broker refused the exchange of queue '{Queue}' because it exists with other settings: {Reason}. The broker cannot change an exchange's settings: delete the exchange, or turn on RabbitMqTransportOptions.RecreateChangedQueues (it needs the management API) so the bus re-creates it.")]
    public static partial void QueueExchangeSettingsRefused(ILogger logger, string queue, string reason);

    [LoggerMessage(EventId = 1514, Level = LogLevel.Error,
        Message = "The broker refused queue '{Queue}' because it exists with other settings: {Reason}. The broker cannot change a queue's settings: delete the queue (its messages go with it), or turn on RabbitMqTransportOptions.RecreateChangedQueues (it needs the management API) so the bus re-creates it and keeps its messages.")]
    public static partial void QueueSettingsRefused(ILogger logger, string queue, string reason);

    [LoggerMessage(EventId = 1515, Level = LogLevel.Error,
        Message = "The broker refused the dead-letter or retry topology of queue '{Queue}' because it exists with other settings: {Reason}. The bus sets these settings itself: delete the exchange or queue that the reason names, or give the dead-letter exchange or queue another name.")]
    public static partial void DeadLetterOrRetrySettingsRefused(ILogger logger, string queue, string reason);

    [LoggerMessage(EventId = 1516, Level = LogLevel.Error,
        Message = "The broker refused a message exchange that queue '{Queue}' subscribes to, because it exists with other settings: {Reason}. To change the settings of a message's exchange, give the message a new exchange name; otherwise make the settings match, or delete the exchange.")]
    public static partial void SubscribedExchangeSettingsRefused(ILogger logger, string queue, string reason);

    [LoggerMessage(EventId = 1517, Level = LogLevel.Error,
        Message = "The broker refused exchange '{Exchange}' for a publish because it exists with other settings: {Reason}. To change the settings of a message's exchange, give the message a new exchange name; otherwise make the settings match, or delete the exchange.")]
    public static partial void PublishedExchangeSettingsRefused(ILogger logger, string exchange, string reason);

    [LoggerMessage(EventId = 1518, Level = LogLevel.Error,
        Message = "The broker refused the fault exchange '{Exchange}' because it exists with other settings: {Reason}. The bus declares it as a durable topic exchange: delete it, or set Messaging:Options:FaultExchangeName to another name.")]
    public static partial void FaultExchangeSettingsRefused(ILogger logger, string exchange, string reason);

    [LoggerMessage(EventId = 1519, Level = LogLevel.Error,
        Message = "Queue '{Queue}' needs a single active consumer, but the queue on the broker has none. The bus consumes it as it is, so every instance gets deliveries and the order across instances does not hold until the topology check re-creates the queue. To keep the order until then, run one instance.")]
    public static partial void SingleActiveConsumerMissing(ILogger logger, string queue);

    [LoggerMessage(EventId = 1520, Level = LogLevel.Information,
        Message = "Draining queue '{Queue}' before its re-create: new messages wait in the holding queue until the consumers have handled the messages in the queue, for at most {DrainSeconds}s.")]
    public static partial void QueueDrainStarted(ILogger logger, string queue, double drainSeconds);

    [LoggerMessage(EventId = 1521, Level = LogLevel.Warning,
        Message = "Queue '{Queue}' did not become idle within {DrainSeconds}s, so it is not re-created yet. The messages that waited in the holding queue go into the queue. No process drains the queue again for {RetryMinutes} minutes, while queue '{BackoffQueue}' holds the back-off; until then the bus re-creates it only at a check that finds it idle. Delete that queue to let the next check drain again.")]
    public static partial void QueueDrainTimedOut(ILogger logger, string queue, double drainSeconds, double retryMinutes, string backoffQueue);

    [LoggerMessage(EventId = 1522, Level = LogLevel.Debug,
        Message = "The holding queue '{HoldingQueue}' of queue '{Queue}' stays: it still holds messages, for example ones that wait for their delivery time. The next check moves the messages that are due.")]
    public static partial void HoldingQueueKept(ILogger logger, string queue, string holdingQueue);

    [LoggerMessage(EventId = 1600, Level = LogLevel.Information,
        Message = "Replayed {MessageCount} messages from dead-letter queue '{DeadLetterQueue}' to queue '{Queue}'.")]
    public static partial void DeadLettersReplayed(ILogger logger, int messageCount, string deadLetterQueue, string queue);
}
