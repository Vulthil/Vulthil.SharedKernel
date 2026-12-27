using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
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
/// a dead-letter queue gives up on is kept, and <see cref="ReplayAsync"/> delivers it to that queue again.
/// </summary>
internal sealed class InMemoryTransport : ITransport, IDeadLetterReplayer
{
    private readonly IMessageConfigurationProvider _provider;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DeliveryDispatcher _dispatcher;
    private readonly TestHarness _harness;
    private readonly DelayedDeliveries _delayedDeliveries;

    // A broker matches a send's queue name exactly, so the names compare ordinally; the order is the configuration's,
    // so a publish runs the queues in the same order on every run.
    private readonly OrderedDictionary<string, InMemoryQueue> _queues = new(StringComparer.Ordinal);

    public InMemoryTransport(
        IMessageConfigurationProvider provider,
        IServiceScopeFactory scopeFactory,
        DeliveryDispatcher dispatcher,
        TestHarness harness,
        DelayedDeliveries delayedDeliveries)
    {
        _provider = provider;
        _scopeFactory = scopeFactory;
        _dispatcher = dispatcher;
        _harness = harness;
        _delayedDeliveries = delayedDeliveries;

        // The plans are built eagerly from the configured queues so the harness works whether or not the host's
        // hosted services are started — a unit test can resolve IPublisher/ITestHarness and assert immediately.
        var handlerFactory = new DeliveryHandlerFactory();
        foreach (var queue in provider.QueueDefinitions)
        {
            var registry = new MessageExecutionRegistry<DeliveryHandler>(provider, handlerFactory);
            registry.RegisterQueue(queue);
            _queues.Add(queue.Name, new InMemoryQueue(queue, registry));
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _delayedDeliveries.Resume();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default) => _delayedDeliveries.PauseAsync(cancellationToken);

    /// <summary>
    /// Delivers a published message: runs the one-way consumers of every queue that consumes the message URN through
    /// the dispatcher, one dispatch per queue, then any ad-hoc <see cref="ITestHarness.Handle{TMessage}"/> stub for that
    /// URN.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> ended the delivery.</exception>
    public async Task DeliverPublishedAsync(MessageEnvelope envelope, CancellationToken cancellationToken)
    {
        foreach (var queue in _queues.Values)
        {
            await DeliverToQueueAsync(queue, envelope, cancellationToken).ConfigureAwait(false);
        }

        await RunStubsAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeliverSentAsync(MessageEnvelope envelope, string queueName, CancellationToken cancellationToken)
    {
        if (_queues.TryGetValue(queueName, out var queue))
        {
            await DeliverToQueueAsync(queue, envelope, cancellationToken).ConfigureAwait(false);
        }

        await RunStubsAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Delivers a request and returns the reply envelope: a registered <see cref="ITestHarness.Respond{TRequest, TResponse}"/>
    /// responder takes precedence, then the request consumer of the first queue that has one for the request URN
    /// (<c>AddRequestConsumer</c> rejects a second request consumer for a request type, so normally only one queue has
    /// one); returns <see langword="null"/> when neither exists.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> ended the delivery before the
    /// request consumer answered.</exception>
    public async Task<MessageEnvelope?> DeliverRequestAsync(MessageEnvelope envelope, CancellationToken cancellationToken)
    {
        var responder = _harness.ResponderFor(envelope.MessageType);
        if (responder is not null)
        {
            var scope = _scopeFactory.CreateAsyncScope();
            await using var _ = scope.ConfigureAwait(false);
            return responder(scope.ServiceProvider, envelope, cancellationToken);
        }

        foreach (var queue in _queues.Values)
        {
            if (queue.Plans.GetPlanByUrn(envelope.MessageType) is { } plan
                && plan.Handlers.FirstOrDefault(handler => handler.Kind == HandlerKind.RequestConsumer) is { } requestConsumer)
            {
                var (_, reply) = await DispatchAsync([requestConsumer], plan, envelope, cancellationToken).ConfigureAwait(false);
                return reply;
            }
        }

        return null;
    }

    /// <remarks>
    /// The number of messages is read once, as the broker transport does, because a message that fails again is kept again.
    /// A message is removed only after its delivery, so a canceled replay keeps it.
    /// </remarks>
    public async Task<int> ReplayAsync(string queueName, int? maximum = null, CancellationToken cancellationToken = default)
    {
        var request = ReplayRequest.Create(_provider, queueName, maximum);
        var deadLettered = _harness.DeadLetteredIn(queueName).Take(request.Maximum).ToList();
        foreach (var envelope in deadLettered)
        {
            await DeliverToQueueAsync(_queues[queueName], envelope, cancellationToken).ConfigureAwait(false);
            _harness.RemoveDeadLettered(queueName, envelope);
        }

        return deadLettered.Count;
    }

    private async Task DeliverToQueueAsync(
        InMemoryQueue queue,
        MessageEnvelope envelope,
        CancellationToken cancellationToken)
    {
        var plan = queue.Plans.GetPlanByUrn(envelope.MessageType);
        if (plan is null)
        {
            return;
        }

        var consumers = plan.Handlers.Where(handler => handler.Kind == HandlerKind.Consumer).ToList();
        var (settlement, _) = await DispatchAsync(consumers, plan, envelope, cancellationToken).ConfigureAwait(false);
        if (settlement == DeliverySettlement.DeadLetter && queue.Definition.DeadLetter is { Enabled: true })
        {
            _harness.KeepDeadLettered(queue.Definition.Name, envelope);
        }
    }

    private async Task<(DeliverySettlement Settlement, MessageEnvelope? Reply)> DispatchAsync(
        List<DeliveryHandler> handlers,
        MessageExecutionPlan<DeliveryHandler> plan,
        MessageEnvelope envelope,
        CancellationToken cancellationToken)
    {
        var message = InMemoryContext.Deserialize(envelope, plan.MessageType.Type, _provider);
        var port = new DeliveryPort(this, envelope, cancellationToken);
        var outcome = await _dispatcher.DispatchAsync(handlers, message, port).ConfigureAwait(false);

        foreach (var _ in outcome.Consumed)
        {
            _harness.RecordConsumed(message, envelope);
        }

        if (outcome.Settlement == DeliverySettlement.Abandon)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return (outcome.Settlement, port.Reply);
    }

    private async Task RunStubsAsync(MessageEnvelope envelope, CancellationToken cancellationToken)
    {
        foreach (var stub in _harness.HandlersFor(envelope.MessageType))
        {
            var scope = _scopeFactory.CreateAsyncScope();
            await using var _ = scope.ConfigureAwait(false);
            await stub(scope.ServiceProvider, envelope, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record InMemoryQueue(QueueDefinition Definition, MessageExecutionRegistry<DeliveryHandler> Plans);

    /// <summary>
    /// The harness's <see cref="IDeliveryPort"/> for one delivery. Retries run in-process, a fault is captured as a
    /// published message and runs the <see cref="ITestHarness.Handle{TMessage}"/> stubs for it, and a request
    /// consumer's reply is kept for the requester.
    /// </summary>
    private sealed class DeliveryPort(InMemoryTransport transport, MessageEnvelope envelope, CancellationToken cancellationToken) : IDeliveryPort
    {
        public int RetryCount => 0;

        public CancellationToken CancellationToken => cancellationToken;

        public bool CanRedeliverLater => false;

        public MessageEnvelope? Reply { get; private set; }

        public MessageContext<TMessage> CreateContext<TMessage>(TMessage message, IServiceProvider services, int retryCount)
            where TMessage : notnull
            => InMemoryContext.Create(services, message, envelope, cancellationToken, retryCount);

        // Retries run back-to-back, so a test never waits out a policy's back-off.
        public Task WaitBeforeRetryAsync(TimeSpan delay)
            => cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

        public Task PublishFaultAsync<TMessage>(Fault<TMessage> fault)
            where TMessage : notnull
        {
            var context = new PublishContext();
            if (envelope.CorrelationId is { } correlationId)
            {
                context.SetCorrelationId(correlationId);
            }

            var faultEnvelope = OutgoingEnvelope.Build(transport._provider, fault, context);
            transport._harness.RecordPublished(fault, faultEnvelope);
            return transport.RunStubsAsync(faultEnvelope, cancellationToken);
        }

        public Task SendReplyAsync(MessageEnvelope reply)
        {
            Reply = reply;
            return Task.CompletedTask;
        }
    }
}
