using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.RabbitMq.Logging;
using Vulthil.Messaging.RabbitMq.Topology;

namespace Vulthil.Messaging.RabbitMq.DeadLetters;

/// <summary>
/// The RabbitMQ <see cref="IDeadLetterReplayer"/>: takes the messages out of the queue's dead-letter queue one by one and
/// publishes each one to the queue's own exchange, the route that a delayed retry takes too. A message leaves the
/// dead-letter queue only after the broker confirmed the publish.
/// </summary>
/// <remarks>
/// <para>
/// Queues can share a dead-letter queue, and the broker cannot fetch the messages of one queue only. So the replay takes
/// every message, holds those of other queues unacknowledged, and returns them together at the end. Returned earlier, the
/// next fetch would get the same message again.
/// </para>
/// <para>
/// A quorum queue counts how often a message was returned, and drops the message without a trace when the count passes the
/// queue's delivery limit: 20 by default since RabbitMQ 4.0, or less with a policy. RabbitMQ 4.0 to 4.2 also count a
/// return like the one above. So a message that was returned <see cref="MaxReturns"/> times is not returned again: a new
/// copy of it, which has no count, takes its place at the end of the dead-letter queue.
/// </para>
/// </remarks>
internal sealed class RabbitMqDeadLetterReplayer(
    IConnection connection,
    IMessageConfigurationProvider messageConfigurationProvider,
    ILogger<RabbitMqDeadLetterReplayer> logger) : IDeadLetterReplayer
{
    private const int MaxReturns = 2;
    private const ulong EveryUnsettledDelivery = 0;

    /// <remarks>
    /// The number of messages is read once, before the first fetch, because a replayed message that fails again comes back
    /// to the end of the same queue: a loop until the queue is empty may never end.
    /// </remarks>
    public async Task<int> ReplayAsync(string queueName, int? maximum = null, CancellationToken cancellationToken = default)
    {
        var request = ReplayRequest.Create(messageConfigurationProvider, queueName, maximum);
        var deadLetterQueue = RabbitMqQueueTopology.ResolveDeadLetter(request.Queue)!.Value.Queue;

        var options = new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);
        var channel = await connection.CreateChannelAsync(options, cancellationToken).ConfigureAwait(false);
        await using var channelScope = channel.ConfigureAwait(false);

        // The broker closes the channel on a publish to an exchange that does not exist, and that return counts toward the
        // delivery limit, so a missing exchange must show before the first message is taken.
        await channel.ExchangeDeclarePassiveAsync(queueName, cancellationToken).ConfigureAwait(false);
        var remaining = await channel.MessageCountAsync(deadLetterQueue, cancellationToken).ConfigureAwait(false);

        var replayed = 0;
        var unsettled = 0;
        try
        {
            while (remaining > 0
                && replayed < request.Maximum
                && await channel.BasicGetAsync(deadLetterQueue, autoAck: false, cancellationToken).ConfigureAwait(false) is { } message)
            {
                remaining--;
                unsettled++;
                var deadLetter = RabbitMqDeadLetter.Read(message);
                var belongsToQueue = string.Equals(deadLetter.QueueName, queueName, StringComparison.Ordinal);
                if (!belongsToQueue && deadLetter.ReturnCount < MaxReturns)
                {
                    continue;
                }

                var outgoing = belongsToQueue
                    ? RabbitMqOutgoingMessages.Replay(deadLetter, queueName)
                    : RabbitMqOutgoingMessages.KeepDeadLettered(deadLetter, deadLetterQueue);
                await MoveAsync(channel, message, outgoing, cancellationToken).ConfigureAwait(false);
                unsettled--;
                replayed += belongsToQueue ? 1 : 0;
            }
        }
        finally
        {
            if (unsettled > 0 && channel.IsOpen)
            {
                await channel.BasicNackAsync(EveryUnsettledDelivery, multiple: true, requeue: true, CancellationToken.None).ConfigureAwait(false);
            }

            MessagingLog.DeadLettersReplayed(logger, replayed, deadLetterQueue, queueName);
        }

        return replayed;
    }

    /// <remarks>
    /// The publish waits for the broker's confirm and is mandatory, so it throws when no queue took the message, and the
    /// acknowledge does not run. A stop between the two leaves the message in both queues; the other order could lose it.
    /// </remarks>
    private static async Task MoveAsync(IChannel channel, BasicGetResult message, RabbitMqOutgoingMessage outgoing, CancellationToken cancellationToken)
    {
        await channel.BasicPublishAsync(outgoing.Exchange, outgoing.RoutingKey, outgoing.Mandatory, outgoing.Properties, outgoing.Body, cancellationToken).ConfigureAwait(false);
        await channel.BasicAckAsync(message.DeliveryTag, multiple: false, CancellationToken.None).ConfigureAwait(false);
    }
}
