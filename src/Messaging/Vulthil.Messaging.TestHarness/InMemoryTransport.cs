using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.TestHarness;

/// <summary>
/// In-memory <see cref="ITransport"/>. Assembles one <see cref="MessageExecutionRegistry{THandler}"/> per configured
/// queue, as a broker transport does, then runs produced messages through the matching consumers in-process with the
/// shared <see cref="DeliveryDispatcher"/> — no broker. Delivery follows the broker's routing: a publish reaches every
/// queue with a subscription that matches its exchange and its routing key, each queue with its own copy and its own
/// retry rounds, and a send reaches only the queue its address names. A send to a queue that is not configured here
/// runs no consumer, because on a broker that queue can belong to another service. Dispatch is synchronous: a
/// publish/send/request completes only after every triggered consumer and stub has run. Only a message with a delivery
/// time runs later (see <see cref="DelayedDeliveries"/>), and a stopped transport holds it until the next start. A
/// delivery that a queue with a dead-letter queue gives up on is kept, and <see cref="ReplayAsync"/> delivers it to
/// that queue again. So is a message that is sent to a queue with no consumer for it.
/// </summary>
internal sealed partial class InMemoryTransport : ITransport, IDeadLetterReplayer
{
    private readonly IMessageConfigurationProvider _provider;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DeliveryDispatcher _dispatcher;
    private readonly TestHarness _harness;
    private readonly DelayedDeliveries _delayedDeliveries;
    private readonly ILogger<InMemoryTransport> _logger;

    // A broker matches a send's queue name exactly, so the names compare ordinally; the order is the configuration's,
    // so a publish runs the queues in the same order on every run.
    private readonly OrderedDictionary<string, InMemoryQueue> _queues = new(StringComparer.Ordinal);

    public InMemoryTransport(
        IMessageConfigurationProvider provider,
        IServiceScopeFactory scopeFactory,
        DeliveryDispatcher dispatcher,
        TestHarness harness,
        DelayedDeliveries delayedDeliveries,
        ILogger<InMemoryTransport> logger)
    {
        _provider = provider;
        _scopeFactory = scopeFactory;
        _dispatcher = dispatcher;
        _harness = harness;
        _delayedDeliveries = delayedDeliveries;
        _logger = logger;

        // The plans are built eagerly from the configured queues so the harness works whether or not the host's
        // hosted services are started — a unit test can resolve IPublisher/ITestHarness and assert immediately.
        foreach (var queue in provider.QueueDefinitions)
        {
            _queues.Add(queue.Name, new InMemoryQueue(queue, provider));
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _delayedDeliveries.Resume();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default) => _delayedDeliveries.PauseAsync(cancellationToken);

    /// <summary>
    /// Delivers a published message: runs the consumers of every queue that the exchange of
    /// <paramref name="configuration"/> routes it to through the dispatcher, one dispatch per queue, then any ad-hoc
    /// <see cref="ITestHarness.Handle{TMessage}"/> stub for its type. A stub stands in for another service, whose
    /// subscriptions are not known here, so it runs with any routing key. What a stub throws, or a queue that cannot
    /// process the message, is added to <paramref name="failures"/> and does not stop the delivery.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> ended the delivery.</exception>
    public async Task DeliverPublishedAsync(
        InMemoryMessage message,
        MessageConfiguration configuration,
        DeliveryFailures failures,
        CancellationToken cancellationToken)
    {
        foreach (var queue in QueuesThatReceive(message, configuration))
        {
            await DeliverToQueueAsync(queue, message, failures, cancellationToken).ConfigureAwait(false);
        }

        await RunStubsAsync(message, failures, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeliverSentAsync(InMemoryMessage message, string queueName, DeliveryFailures failures, CancellationToken cancellationToken)
    {
        if (_queues.TryGetValue(queueName, out var queue))
        {
            await DeliverToQueueAsync(queue, message, failures, cancellationToken).ConfigureAwait(false);
        }

        await RunStubsAsync(message, failures, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Delivers a request to every queue that the exchange of <paramref name="configuration"/> routes it to, as a broker
    /// does, and returns the reply envelope. The reply comes from a registered
    /// <see cref="ITestHarness.Respond{TRequest, TResponse}"/> responder, which stands in for the request consumer, or from
    /// the request consumer (<c>AddRequestConsumer</c> rejects a second one for a request type); it is
    /// <see langword="null"/> when none of them gets the request or can read it, because on a broker nobody answers then.
    /// The exception of that read, and what a stub throws for a message that the responder or a consumer publishes, is
    /// added to <paramref name="failures"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> ended the delivery.</exception>
    public async Task<MessageEnvelope?> DeliverRequestAsync(
        InMemoryMessage message,
        MessageConfiguration configuration,
        DeliveryFailures failures,
        CancellationToken cancellationToken)
    {
        var responder = _harness.ResponderFor(message.Envelope.MessageType);
        var reply = responder is null
            ? null
            : await RespondAsync(responder, message, failures, cancellationToken).ConfigureAwait(false);

        foreach (var queue in QueuesThatReceive(message, configuration))
        {
            if (queue.GetPlan(message.Envelope.MessageType) is not { } plan)
            {
                RejectWithoutConsumer(queue, message);
                continue;
            }

            // The responder also stands in for a queue that has only the request consumer, so that queue gets no message.
            var handlers = responder is null
                ? plan.Handlers
                : plan.Handlers.Where(static handler => handler.Kind != HandlerKind.RequestConsumer).ToList();
            if (handlers.Count > 0)
            {
                reply = await RunConsumersAsync(queue, plan, handlers, message, failures, cancellationToken).ConfigureAwait(false) ?? reply;
            }
        }

        return reply;
    }

    /// <remarks>
    /// The number of messages is read once, as the broker transport does, because a message that fails again is kept again.
    /// A message is removed only after its delivery, so a canceled replay keeps it. What a stub throws comes after the last
    /// message, because the exception hides from the caller how many messages were replayed.
    /// </remarks>
    public async Task<int> ReplayAsync(string queueName, int? maximum = null, CancellationToken cancellationToken = default)
    {
        var request = ReplayRequest.Create(_provider, queueName, maximum);
        var deadLettered = _harness.DeadLetteredIn(queueName).Take(request.Maximum).ToList();
        return await DeliveryFailures.RunAsync(async failures =>
        {
            foreach (var message in deadLettered)
            {
                await DeliverToQueueAsync(_queues[queueName], message, failures, cancellationToken).ConfigureAwait(false);
                _harness.RemoveDeadLettered(queueName, message);
            }

            return deadLettered.Count;
        }, cancellationToken).ConfigureAwait(false);
    }

    private IEnumerable<InMemoryQueue> QueuesThatReceive(InMemoryMessage message, MessageConfiguration configuration)
        => _queues.Values.Where(queue => queue.Receives(configuration, message.RoutingKey));

    private async Task<MessageEnvelope?> RespondAsync(
        AdHocResponder responder,
        InMemoryMessage message,
        DeliveryFailures failures,
        CancellationToken cancellationToken)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        await using var _ = scope.ConfigureAwait(false);
        try
        {
            return responder(scope.ServiceProvider, message, cancellationToken);
        }
        catch (Exception exception)
        {
            // The responder answers with a fault when the test's function throws, so it throws only for a request that
            // it cannot read.
            failures.Add(exception);
            return null;
        }
    }

    private async Task DeliverToQueueAsync(
        InMemoryQueue queue,
        InMemoryMessage message,
        DeliveryFailures failures,
        CancellationToken cancellationToken)
    {
        if (queue.GetPlan(message.Envelope.MessageType) is { } plan)
        {
            await RunConsumersAsync(queue, plan, plan.Handlers, message, failures, cancellationToken).ConfigureAwait(false);
            return;
        }

        RejectWithoutConsumer(queue, message);
    }

    // A message arrives at a queue that does not consume it when a send names the queue, or when two message types share an
    // exchange. The broker does not tell the sender, so the call completes and the log is the only sign.
    private void RejectWithoutConsumer(InMemoryQueue queue, InMemoryMessage message)
    {
        LogNoConsumer(_logger, queue.Definition.Name, message.Envelope.MessageType.AbsoluteUri);
        DeadLetter(queue, message);
    }

    // A one-way message can have a request consumer too. Nobody waits for its reply then, so the caller drops it.
    private async Task<MessageEnvelope?> RunConsumersAsync(
        InMemoryQueue queue,
        MessageExecutionPlan<DeliveryHandler> plan,
        IReadOnlyCollection<DeliveryHandler> handlers,
        InMemoryMessage message,
        DeliveryFailures failures,
        CancellationToken cancellationToken)
    {
        var port = new DeliveryPort(this, message, failures, canRedeliverLater: !queue.IsPartitioned, cancellationToken);
        var pending = handlers;
        DeliveryOutcome? outcome;
        while ((outcome = await TryDispatchAsync(queue, plan, pending, message, port, failures, cancellationToken).ConfigureAwait(false))
            is { Settlement: DeliverySettlement.RedeliverLater })
        {
            cancellationToken.ThrowIfCancellationRequested();
            port.RetryCount = outcome.RedeliveryRetryCount;
            pending = plan.Handlers.Where(handler => outcome.RedeliveryHandlerIdentities.Contains(handler.Identity)).ToList();
        }

        if (outcome is null or { Settlement: DeliverySettlement.DeadLetter })
        {
            DeadLetter(queue, message);
        }

        return port.Reply;
    }

    // Returns null for a message that the queue rejects with no retry and no fault, as a broker transport does. The test
    // has no other sign of that, so the exception goes to the failures.
    private async Task<DeliveryOutcome?> TryDispatchAsync(
        InMemoryQueue queue,
        MessageExecutionPlan<DeliveryHandler> plan,
        IReadOnlyCollection<DeliveryHandler> handlers,
        InMemoryMessage message,
        DeliveryPort port,
        DeliveryFailures failures,
        CancellationToken cancellationToken)
    {
        if (!TryRead(plan, message, failures, out var body))
        {
            return null;
        }

        try
        {
            queue.ReadPartitionKey(plan, body, message);
            return await DispatchAsync(handlers, body, message, port, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The dispatcher settles what a consumer throws, so this comes from outside of it: from a partition key selector,
            // or for example from a scoped service that throws when the scope of the consumer ends.
            failures.Add(exception);
            return null;
        }
    }

    private bool TryRead(
        MessageExecutionPlan<DeliveryHandler> plan,
        InMemoryMessage message,
        DeliveryFailures failures,
        [NotNullWhen(true)] out object? body)
    {
        try
        {
            body = InMemoryContext.Deserialize(message, plan.MessageType.Type, _provider);
            return true;
        }
        catch (Exception exception)
        {
            failures.Add(exception);
            body = null;
            return false;
        }
    }

    private void DeadLetter(InMemoryQueue queue, InMemoryMessage message)
    {
        if (queue.Definition.DeadLetter is { Enabled: true })
        {
            _harness.KeepDeadLettered(queue.Definition.Name, message);
        }
    }

    private async Task<DeliveryOutcome> DispatchAsync(
        IReadOnlyCollection<DeliveryHandler> handlers,
        object body,
        InMemoryMessage message,
        DeliveryPort port,
        CancellationToken cancellationToken)
    {
        var outcome = await _dispatcher.DispatchAsync(handlers, body, port).ConfigureAwait(false);

        foreach (var _ in outcome.Consumed)
        {
            _harness.RecordConsumed(body, message.Envelope);
        }

        if (outcome.Settlement == DeliverySettlement.Abandon || port.EndedInStub)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return outcome;
    }

    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> ended the delivery.</exception>
    private async Task RunStubsAsync(InMemoryMessage message, DeliveryFailures failures, CancellationToken cancellationToken)
    {
        foreach (var stub in _harness.HandlersFor(message.Envelope.MessageType))
        {
            try
            {
                await RunStubAsync(stub, message, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failures.Add(exception);
            }
        }
    }

    private async Task RunStubAsync(AdHocHandler stub, InMemoryMessage message, CancellationToken cancellationToken)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        await using var _ = scope.ConfigureAwait(false);
        await stub(scope.ServiceProvider, message, cancellationToken).ConfigureAwait(false);
    }

    // The event id and the level are those of the RabbitMQ transport, so a test sees the sign that production gives.
    [LoggerMessage(EventId = 1101, Level = LogLevel.Warning,
        Message = "No consumer of queue '{Queue}' handles the message type '{MessageType}'. The queue rejects the message, and a dead-letter queue keeps it.")]
    private static partial void LogNoConsumer(ILogger logger, string queue, string messageType);

    /// <summary>
    /// The harness's <see cref="IDeliveryPort"/> for one delivery. Retries run back-to-back, a fault is captured as a
    /// published message and runs the <see cref="ITestHarness.Handle{TMessage}"/> stubs for it, and a request
    /// consumer's reply is kept for the requester.
    /// </summary>
    private sealed class DeliveryPort(
        InMemoryTransport transport,
        InMemoryMessage delivered,
        DeliveryFailures failures,
        bool canRedeliverLater,
        CancellationToken cancellationToken) : IDeliveryPort
    {
        public int RetryCount { get; set; }

        public CancellationToken CancellationToken => cancellationToken;

        // A broker reads a retry copy again, so a consumer never sees what it changed in the message before. A partitioned
        // queue retries in-process, because a copy would come after the later messages of its key.
        public bool CanRedeliverLater => canRedeliverLater;

        public MessageEnvelope? Reply { get; private set; }

        /// <summary>
        /// Gets whether <see cref="CancellationToken"/> ended the delivery while a stub ran for a fault. The dispatcher
        /// cannot see that, because <see cref="PublishFaultAsync"/> must not throw.
        /// </summary>
        public bool EndedInStub { get; private set; }

        public MessageContext<TMessage> CreateContext<TMessage>(TMessage message, IServiceProvider services, int retryCount)
            where TMessage : notnull
            => InMemoryContext.Create(services, message, delivered, cancellationToken, retryCount);

        // Retries run back-to-back, so a test never waits out a policy's back-off.
        public Task WaitBeforeRetryAsync(TimeSpan delay)
            => cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

        public async Task PublishFaultAsync<TMessage>(Fault<TMessage> fault)
            where TMessage : notnull
        {
            try
            {
                var published = BuildFaultMessage(fault);
                transport._harness.RecordPublished(fault, published.Envelope);
                await transport.RunStubsAsync(published, failures, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                EndedInStub = true;
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        public Task SendReplyAsync(MessageEnvelope reply)
        {
            Reply = reply;
            return Task.CompletedTask;
        }

        private InMemoryMessage BuildFaultMessage<TMessage>(Fault<TMessage> fault)
            where TMessage : notnull
        {
            var context = new PublishContext();
            if (delivered.Envelope.CorrelationId is { } correlationId)
            {
                context.SetCorrelationId(correlationId);
            }

            // A broker routes a fault to its fault address, or by the type of the failed message to the fault exchange.
            var routingKey = fault.OriginalContext.FaultAddress is { } faultAddress
                ? InMemorySendEndpointProvider.ResolveQueueName(faultAddress)
                : delivered.Envelope.MessageType.AbsoluteUri;
            return new InMemoryMessage(OutgoingEnvelope.Build(transport._provider, fault, context), routingKey);
        }
    }
}
