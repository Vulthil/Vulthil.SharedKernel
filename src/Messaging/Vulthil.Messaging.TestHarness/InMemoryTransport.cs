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
/// queue that consumes the message, each queue with its own copy and its own retry rounds, and a send reaches only the
/// queue its address names. A send to a queue that is not configured here runs no consumer, because on a broker that
/// queue can belong to another service. Dispatch is synchronous: a publish/send/request completes only after every
/// triggered consumer and stub has run. Only a message with a delivery time runs later (see
/// <see cref="DelayedDeliveries"/>), and a stopped transport holds it until the next start. A delivery that a queue with
/// a dead-letter queue gives up on is kept, and <see cref="ReplayAsync"/> delivers it to that queue again. So is a message
/// that is sent to a queue with no consumer for it.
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
        var handlerFactory = new DeliveryHandlerFactory();
        foreach (var queue in provider.QueueDefinitions)
        {
            var registry = new MessageExecutionRegistry<DeliveryHandler>(provider, handlerFactory);
            registry.RegisterQueue(queue);
            _queues.Add(queue.Name, new InMemoryQueue(queue, registry, registry.IsQueuePartitioned(queue)));
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _delayedDeliveries.Resume();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default) => _delayedDeliveries.PauseAsync(cancellationToken);

    /// <summary>
    /// Delivers a published message: runs the consumers of every queue that consumes the message URN through the
    /// dispatcher, one dispatch per queue, then any ad-hoc <see cref="ITestHarness.Handle{TMessage}"/> stub for that
    /// URN. What a stub throws, or a queue that cannot process the message, is added to <paramref name="failures"/> and
    /// does not stop the delivery.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> ended the delivery.</exception>
    public async Task DeliverPublishedAsync(MessageEnvelope envelope, DeliveryFailures failures, CancellationToken cancellationToken)
    {
        foreach (var queue in _queues.Values)
        {
            if (queue.Plans.GetPlanByUrn(envelope.MessageType) is { } plan)
            {
                await DeliverToQueueAsync(queue, plan, plan.Handlers, envelope, failures, cancellationToken).ConfigureAwait(false);
            }
        }

        await RunStubsAsync(envelope, failures, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeliverSentAsync(MessageEnvelope envelope, string queueName, DeliveryFailures failures, CancellationToken cancellationToken)
    {
        if (_queues.TryGetValue(queueName, out var queue))
        {
            await DeliverToNamedQueueAsync(queue, envelope, failures, cancellationToken).ConfigureAwait(false);
        }

        await RunStubsAsync(envelope, failures, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Delivers a request to every queue that consumes the request URN, as a broker does, and returns the reply envelope.
    /// The reply comes from a registered <see cref="ITestHarness.Respond{TRequest, TResponse}"/> responder, which stands in
    /// for the request consumer, or from the request consumer (<c>AddRequestConsumer</c> rejects a second one for a request
    /// type); it is <see langword="null"/> when neither exists or when it cannot read the request, because on a broker
    /// nobody answers then. The exception of that read, and what a stub throws for a message that the responder or a
    /// consumer publishes, is added to <paramref name="failures"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> ended the delivery.</exception>
    public async Task<MessageEnvelope?> DeliverRequestAsync(MessageEnvelope envelope, DeliveryFailures failures, CancellationToken cancellationToken)
    {
        var responder = _harness.ResponderFor(envelope.MessageType);
        var reply = responder is null
            ? null
            : await RespondAsync(responder, envelope, failures, cancellationToken).ConfigureAwait(false);

        foreach (var queue in _queues.Values)
        {
            if (queue.Plans.GetPlanByUrn(envelope.MessageType) is not { } plan)
            {
                continue;
            }

            // The responder also stands in for a queue that has only the request consumer, so that queue gets no message.
            var handlers = responder is null
                ? plan.Handlers
                : plan.Handlers.Where(static handler => handler.Kind != HandlerKind.RequestConsumer).ToList();
            if (handlers.Count > 0)
            {
                reply = await DeliverToQueueAsync(queue, plan, handlers, envelope, failures, cancellationToken).ConfigureAwait(false) ?? reply;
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
            foreach (var envelope in deadLettered)
            {
                await DeliverToNamedQueueAsync(_queues[queueName], envelope, failures, cancellationToken).ConfigureAwait(false);
                _harness.RemoveDeadLettered(queueName, envelope);
            }

            return deadLettered.Count;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MessageEnvelope?> RespondAsync(
        AdHocResponder responder,
        MessageEnvelope envelope,
        DeliveryFailures failures,
        CancellationToken cancellationToken)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        await using var _ = scope.ConfigureAwait(false);
        try
        {
            return responder(scope.ServiceProvider, envelope, cancellationToken);
        }
        catch (Exception exception)
        {
            // The responder answers with a fault when the test's function throws, so it throws only for a request that
            // it cannot read.
            failures.Add(exception);
            return null;
        }
    }

    private async Task DeliverToNamedQueueAsync(
        InMemoryQueue queue,
        MessageEnvelope envelope,
        DeliveryFailures failures,
        CancellationToken cancellationToken)
    {
        if (queue.Plans.GetPlanByUrn(envelope.MessageType) is { } plan)
        {
            await DeliverToQueueAsync(queue, plan, plan.Handlers, envelope, failures, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Only a message that names its queue can arrive at a queue that does not consume it. The broker does not tell the
        // sender, so the send completes and the log is the only sign.
        LogNoConsumer(_logger, queue.Definition.Name, envelope.MessageType.AbsoluteUri);
        DeadLetter(queue, envelope);
    }

    // A one-way message can have a request consumer too. Nobody waits for its reply then, so the caller drops it.
    private async Task<MessageEnvelope?> DeliverToQueueAsync(
        InMemoryQueue queue,
        MessageExecutionPlan<DeliveryHandler> plan,
        IReadOnlyCollection<DeliveryHandler> handlers,
        MessageEnvelope envelope,
        DeliveryFailures failures,
        CancellationToken cancellationToken)
    {
        var port = new DeliveryPort(this, envelope, failures, canRedeliverLater: !queue.IsPartitioned, cancellationToken);
        var pending = handlers;
        DeliveryOutcome? outcome;
        while ((outcome = await TryDispatchAsync(plan, pending, envelope, port, failures, cancellationToken).ConfigureAwait(false))
            is { Settlement: DeliverySettlement.RedeliverLater })
        {
            cancellationToken.ThrowIfCancellationRequested();
            port.RetryCount = outcome.RedeliveryRetryCount;
            pending = plan.Handlers.Where(handler => outcome.RedeliveryHandlerIdentities.Contains(handler.Identity)).ToList();
        }

        if (outcome is null or { Settlement: DeliverySettlement.DeadLetter })
        {
            DeadLetter(queue, envelope);
        }

        return port.Reply;
    }

    // Returns null for a message that the queue rejects with no retry and no fault, as a broker transport does. The test
    // has no other sign of that, so the exception goes to the failures.
    private async Task<DeliveryOutcome?> TryDispatchAsync(
        MessageExecutionPlan<DeliveryHandler> plan,
        IReadOnlyCollection<DeliveryHandler> handlers,
        MessageEnvelope envelope,
        DeliveryPort port,
        DeliveryFailures failures,
        CancellationToken cancellationToken)
    {
        if (!TryRead(plan, envelope, failures, out var message))
        {
            return null;
        }

        try
        {
            return await DispatchAsync(handlers, message, envelope, port, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The dispatcher settles what a consumer throws, so this comes from outside of it, for example from a scoped
            // service that throws when the scope of the consumer ends.
            failures.Add(exception);
            return null;
        }
    }

    private bool TryRead(
        MessageExecutionPlan<DeliveryHandler> plan,
        MessageEnvelope envelope,
        DeliveryFailures failures,
        [NotNullWhen(true)] out object? message)
    {
        try
        {
            message = InMemoryContext.Deserialize(envelope, plan.MessageType.Type, _provider);
            return true;
        }
        catch (Exception exception)
        {
            failures.Add(exception);
            message = null;
            return false;
        }
    }

    private void DeadLetter(InMemoryQueue queue, MessageEnvelope envelope)
    {
        if (queue.Definition.DeadLetter is { Enabled: true })
        {
            _harness.KeepDeadLettered(queue.Definition.Name, envelope);
        }
    }

    private async Task<DeliveryOutcome> DispatchAsync(
        IReadOnlyCollection<DeliveryHandler> handlers,
        object message,
        MessageEnvelope envelope,
        DeliveryPort port,
        CancellationToken cancellationToken)
    {
        var outcome = await _dispatcher.DispatchAsync(handlers, message, port).ConfigureAwait(false);

        foreach (var _ in outcome.Consumed)
        {
            _harness.RecordConsumed(message, envelope);
        }

        if (outcome.Settlement == DeliverySettlement.Abandon || port.EndedInStub)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return outcome;
    }

    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> ended the delivery.</exception>
    private async Task RunStubsAsync(MessageEnvelope envelope, DeliveryFailures failures, CancellationToken cancellationToken)
    {
        foreach (var stub in _harness.HandlersFor(envelope.MessageType))
        {
            try
            {
                await RunStubAsync(stub, envelope, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failures.Add(exception);
            }
        }
    }

    private async Task RunStubAsync(AdHocHandler stub, MessageEnvelope envelope, CancellationToken cancellationToken)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        await using var _ = scope.ConfigureAwait(false);
        await stub(scope.ServiceProvider, envelope, cancellationToken).ConfigureAwait(false);
    }

    // The event id and the level are those of the RabbitMQ transport, so a test sees the sign that production gives.
    [LoggerMessage(EventId = 1101, Level = LogLevel.Warning,
        Message = "No consumer of queue '{Queue}' handles the message type '{MessageType}'. The queue rejects the message, and a dead-letter queue keeps it.")]
    private static partial void LogNoConsumer(ILogger logger, string queue, string messageType);

    private sealed record InMemoryQueue(QueueDefinition Definition, MessageExecutionRegistry<DeliveryHandler> Plans, bool IsPartitioned);

    /// <summary>
    /// The harness's <see cref="IDeliveryPort"/> for one delivery. Retries run back-to-back, a fault is captured as a
    /// published message and runs the <see cref="ITestHarness.Handle{TMessage}"/> stubs for it, and a request
    /// consumer's reply is kept for the requester.
    /// </summary>
    private sealed class DeliveryPort(
        InMemoryTransport transport,
        MessageEnvelope envelope,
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
            => InMemoryContext.Create(services, message, envelope, cancellationToken, retryCount);

        // Retries run back-to-back, so a test never waits out a policy's back-off.
        public Task WaitBeforeRetryAsync(TimeSpan delay)
            => cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

        public async Task PublishFaultAsync<TMessage>(Fault<TMessage> fault)
            where TMessage : notnull
        {
            try
            {
                var faultEnvelope = BuildFaultEnvelope(fault);
                transport._harness.RecordPublished(fault, faultEnvelope);
                await transport.RunStubsAsync(faultEnvelope, failures, cancellationToken).ConfigureAwait(false);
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

        private MessageEnvelope BuildFaultEnvelope<TMessage>(Fault<TMessage> fault)
            where TMessage : notnull
        {
            var context = new PublishContext();
            if (envelope.CorrelationId is { } correlationId)
            {
                context.SetCorrelationId(correlationId);
            }

            return OutgoingEnvelope.Build(transport._provider, fault, context);
        }
    }
}
