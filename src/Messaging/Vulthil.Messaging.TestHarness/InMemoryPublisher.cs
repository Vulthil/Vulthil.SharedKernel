using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.TestHarness;

/// <summary>
/// In-memory transport publisher: captures every published message, then dispatches it to consumers in-process, at once or
/// at its delivery time.
/// </summary>
internal sealed class InMemoryPublisher : ITransportPublisher
{
    private readonly IMessageConfigurationProvider _provider;
    private readonly InMemoryTransport _transport;
    private readonly TestHarness _harness;
    private readonly DelayedDeliveries _delayedDeliveries;

    public InMemoryPublisher(IMessageConfigurationProvider provider, InMemoryTransport transport, TestHarness harness, DelayedDeliveries delayedDeliveries)
    {
        _provider = provider;
        _transport = transport;
        _harness = harness;
        _delayedDeliveries = delayedDeliveries;
    }

    public async Task PublishAsync(object message, PublishContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(context);

        var configuration = _provider.GetMessageConfiguration(message.GetType());
        var envelope = OutgoingEnvelope.Build(_provider, message, context);
        var published = new InMemoryMessage(envelope, OutgoingEnvelope.ResolveRoutingKey(message, context, configuration));
        _harness.RecordPublished(message, envelope, context.DeliveryTime);
        await _delayedDeliveries.DeliverAsync(
            context.DeliveryTime,
            (failures, deliveryEnd) => _transport.DeliverPublishedAsync(published, configuration, failures, deliveryEnd),
            cancellationToken).ConfigureAwait(false);
    }
}
