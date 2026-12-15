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
        Message = "Stale binding check of queue '{Queue}' removed nothing: the management API does not list every consumer of the queue yet, or not every consumer runs the same topology as this process.")]
    public static partial void StaleBindingCheckSkipped(ILogger logger, string queue);

    [LoggerMessage(EventId = 1502, Level = LogLevel.Warning,
        Message = "Stale binding check of queue '{Queue}' failed; it runs again after the next interval.")]
    public static partial void StaleBindingCheckFailed(ILogger logger, Exception exception, string queue);

    [LoggerMessage(EventId = 1503, Level = LogLevel.Warning,
        Message = "The RabbitMQ management API shows no consumer details for queue '{Queue}' (the broker may not collect statistics), so no stale binding is removed from it.")]
    public static partial void ConsumerDetailsUnavailable(ILogger logger, string queue);

    [LoggerMessage(EventId = 1504, Level = LogLevel.Error,
        Message = "Stale binding removal is off for this start: the RabbitMQ management API address is unknown.")]
    public static partial void ManagementEndpointUnavailable(ILogger logger, Exception exception);
}
