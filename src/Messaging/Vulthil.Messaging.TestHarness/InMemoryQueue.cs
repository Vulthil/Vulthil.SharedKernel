using Vulthil.Messaging.Queues;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.TestHarness;

internal sealed class InMemoryQueue
{
    private readonly MessageExecutionRegistry<DeliveryHandler> _plans;
    private readonly List<(string Exchange, string Pattern)> _bindings;
    private readonly Dictionary<Uri, Func<object, InMemoryMessage, string?>> _partitionKeyReaders;

    public InMemoryQueue(QueueDefinition definition, IMessageConfigurationProvider provider)
    {
        Definition = definition;
        _plans = new MessageExecutionRegistry<DeliveryHandler>(provider, new DeliveryHandlerFactory());
        _plans.RegisterQueue(definition);
        IsPartitioned = _plans.IsQueuePartitioned(definition);
        _bindings = definition.Subscriptions
            .Select(subscription => (provider.GetMessageConfiguration(subscription.MessageType.Type).Exchange, subscription.RoutingKey ?? string.Empty))
            .ToList();
        _partitionKeyReaders = _plans.Plans
            .Where(static plan => plan.Partition is not null)
            .ToDictionary(static plan => plan.Urn, static plan => PartitionKeyReader.Create(plan.MessageType.Type, plan.Partition!.KeySelector));
    }

    public QueueDefinition Definition { get; }

    public bool IsPartitioned { get; }

    public MessageExecutionPlan<DeliveryHandler>? GetPlan(Uri messageType) => _plans.GetPlanByUrn(messageType);

    public bool Receives(MessageConfiguration published, string routingKey) => _bindings.Exists(binding =>
        string.Equals(binding.Exchange, published.Exchange, StringComparison.Ordinal)
        && RoutingKeyPattern.Matches(published.ExchangeType, binding.Pattern, routingKey));

    // The harness has no lanes, so nothing uses the key. A selector that throws is what counts: a broker transport rejects
    // the message then, and a test must not stay green.
    public void ReadPartitionKey(MessageExecutionPlan<DeliveryHandler> plan, object body, InMemoryMessage message)
        => _partitionKeyReaders.GetValueOrDefault(plan.Urn)?.Invoke(body, message);
}
