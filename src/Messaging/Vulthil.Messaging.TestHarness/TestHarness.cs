using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.Extensions.Testing;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.TestHarness;

/// <summary>Runs a registered ad-hoc stub for a delivered message of a known type.</summary>
internal delegate Task AdHocHandler(IServiceProvider scope, InMemoryMessage message, CancellationToken cancellationToken);

/// <summary>Runs a registered ad-hoc responder for a delivered request, returning the reply envelope.</summary>
internal delegate MessageEnvelope AdHocResponder(IServiceProvider scope, InMemoryMessage message, CancellationToken cancellationToken);

/// <summary>
/// Default <see cref="ITestHarness"/>: a thread-safe in-memory log of produced/consumed messages plus the
/// ad-hoc stubs registered through <see cref="Handle{TMessage}"/> and <see cref="Respond{TRequest, TResponse}"/>.
/// Stubs are keyed by the message wire URN so the in-memory transport can match a delivery without a CLR type. As an
/// <see cref="IResettableTestState"/>, a reset clears the log, the stubs and the dead-lettered messages, which are kept per
/// queue for a replay, and drops the messages that wait for their delivery time.
/// </summary>
internal sealed class TestHarness : ITestHarness, IResettableTestState
{
    private readonly IMessageConfigurationProvider _provider;
    private readonly DelayedDeliveries _delayedDeliveries;

    private readonly ConcurrentQueue<RecordedMessage> _published = new();
    private readonly ConcurrentQueue<RecordedMessage> _sent = new();
    private readonly ConcurrentQueue<RecordedMessage> _consumed = new();
    private readonly ConcurrentQueue<RecordedMessage> _requested = new();

    private readonly ConcurrentDictionary<Uri, ImmutableList<AdHocHandler>> _handlers = new();
    private readonly ConcurrentDictionary<Uri, AdHocResponder> _responders = new();
    private readonly ConcurrentDictionary<string, ImmutableList<InMemoryMessage>> _deadLettered = new(StringComparer.Ordinal);

    public TestHarness(IMessageConfigurationProvider provider, DelayedDeliveries delayedDeliveries)
    {
        _provider = provider;
        _delayedDeliveries = delayedDeliveries;
    }

    public IReadOnlyList<CapturedMessage<TMessage>> Published<TMessage>() where TMessage : notnull => Project<TMessage>(_published);
    public IReadOnlyList<CapturedMessage<TMessage>> Sent<TMessage>() where TMessage : notnull => Project<TMessage>(_sent);
    public IReadOnlyList<CapturedMessage<TMessage>> Consumed<TMessage>() where TMessage : notnull => Project<TMessage>(_consumed);
    public IReadOnlyList<CapturedMessage<TMessage>> Requested<TMessage>() where TMessage : notnull => Project<TMessage>(_requested);

    public void Handle<TMessage>(Func<IMessageContext<TMessage>, Task> handler) where TMessage : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        var built = BuildHandler(handler);
        var urn = _provider.GetUrn(typeof(TMessage));
        _handlers.AddOrUpdate(urn, _ => [built], (_, existing) => existing.Add(built));
    }

    public void Respond<TRequest, TResponse>(Func<IMessageContext<TRequest>, TResponse> responder)
        where TRequest : notnull
        where TResponse : notnull
    {
        ArgumentNullException.ThrowIfNull(responder);
        _responders[_provider.GetUrn(typeof(TRequest))] = BuildResponder(responder);
    }

    public Task WaitForDueMessagesAsync(CancellationToken cancellationToken = default) => _delayedDeliveries.WaitForDueAsync(cancellationToken);

    public void Clear()
    {
        _published.Clear();
        _sent.Clear();
        _consumed.Clear();
        _requested.Clear();
    }

    /// <remarks>
    /// The delayed deliveries end first, so none of them records or dead-letters a message after the logs are cleared.
    /// </remarks>
    public async ValueTask ResetAsync(CancellationToken cancellationToken = default)
    {
        await _delayedDeliveries.ResetAsync(cancellationToken).ConfigureAwait(false);
        Clear();
        _handlers.Clear();
        _responders.Clear();
        _deadLettered.Clear();
    }

    internal void RecordPublished(object message, MessageEnvelope envelope, DateTimeOffset? deliveryTime = null)
        => _published.Enqueue(new RecordedMessage(message, envelope, DeliveryTime: deliveryTime));
    internal void RecordSent(object message, MessageEnvelope envelope, Uri destinationAddress, DateTimeOffset? deliveryTime)
        => _sent.Enqueue(new RecordedMessage(message, envelope, destinationAddress, deliveryTime));
    internal void RecordConsumed(object message, MessageEnvelope envelope) => _consumed.Enqueue(new RecordedMessage(message, envelope));
    internal void RecordRequested(object message, MessageEnvelope envelope) => _requested.Enqueue(new RecordedMessage(message, envelope));

    internal IReadOnlyList<InMemoryMessage> DeadLetteredIn(string queueName) => _deadLettered.GetValueOrDefault(queueName, []);
    internal void KeepDeadLettered(string queueName, InMemoryMessage message)
        => _deadLettered.AddOrUpdate(queueName, _ => [message], (_, kept) => kept.Add(message));
    internal void RemoveDeadLettered(string queueName, InMemoryMessage message)
        => _deadLettered.AddOrUpdate(queueName, [], (_, kept) => kept.Remove(message));

    internal IReadOnlyList<AdHocHandler> HandlersFor(Uri urn)
        => _handlers.TryGetValue(urn, out var handlers) ? handlers : [];

    internal AdHocResponder? ResponderFor(Uri urn) => _responders.GetValueOrDefault(urn);

    private AdHocHandler BuildHandler<TMessage>(Func<IMessageContext<TMessage>, Task> handler) where TMessage : notnull
        => (scope, message, ct) =>
        {
            var body = (TMessage)InMemoryContext.Deserialize(message, typeof(TMessage), _provider);
            var context = InMemoryContext.Create(scope, body, message, ct);
            return handler(context);
        };

    private AdHocResponder BuildResponder<TRequest, TResponse>(Func<IMessageContext<TRequest>, TResponse> responder)
        where TRequest : notnull
        where TResponse : notnull
        => (scope, message, ct) =>
        {
            var body = (TRequest)InMemoryContext.Deserialize(message, typeof(TRequest), _provider);
            var context = InMemoryContext.Create(scope, body, message, ct);

            try
            {
                return RpcReply.Success(responder(context), _provider, message.Envelope.RequestId, message.Envelope.CorrelationId);
            }
            catch (Exception ex)
            {
                return RpcReply.Fault(ex, _provider, message.Envelope.RequestId, message.Envelope.CorrelationId);
            }
        };

    private static List<CapturedMessage<TMessage>> Project<TMessage>(ConcurrentQueue<RecordedMessage> log) where TMessage : notnull
        => log.Where(entry => entry.Message is TMessage)
            .Select(entry => new CapturedMessage<TMessage>((TMessage)entry.Message, entry.Envelope)
            {
                DestinationAddress = entry.DestinationAddress,
                DeliveryTime = entry.DeliveryTime,
            })
            .ToList();

    private sealed record RecordedMessage(object Message, MessageEnvelope Envelope, Uri? DestinationAddress = null, DateTimeOffset? DeliveryTime = null);
}
