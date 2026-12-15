using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Vulthil.Messaging.RabbitMq.Consumers;

/// <summary>
/// The consumer of a <see cref="RabbitMqConsumerWorker"/>. It also reports a cancel that the broker sends on its own,
/// for example when the queue is deleted: <see cref="AsyncEventingBasicConsumer.UnregisteredAsync"/> fires for that
/// cancel and for the worker's own cancel alike, so it cannot tell the two apart.
/// </summary>
internal sealed class RabbitMqWorkerConsumer(IChannel channel, Func<Task> canceledByBroker) : AsyncEventingBasicConsumer(channel)
{
    /// <inheritdoc />
    public override async Task HandleBasicCancelAsync(string consumerTag, CancellationToken cancellationToken = default)
    {
        await base.HandleBasicCancelAsync(consumerTag, cancellationToken).ConfigureAwait(false);
        await canceledByBroker().ConfigureAwait(false);
    }
}
