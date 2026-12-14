using RabbitMQ.Client;

namespace Vulthil.Messaging.RabbitMq.Topology;

internal interface IStaleBindingSweeperFactory
{
    /// <summary>
    /// Starts a sweeper for the queues of one bus start, or returns <see langword="null"/> when stale binding removal
    /// is off.
    /// </summary>
    StaleBindingSweeper? Start(IConnection connection, IReadOnlyList<ConsumedQueue> queues);
}
