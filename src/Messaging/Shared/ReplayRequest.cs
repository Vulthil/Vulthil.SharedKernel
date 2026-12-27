using Vulthil.Messaging.Queues;

namespace Vulthil.Messaging;

/// <summary>
/// The checked arguments of one <c>IDeadLetterReplayer.ReplayAsync</c> call. The RabbitMQ transport and the test harness
/// both compile this file, so a wrong call fails in a test the same way as on the broker.
/// </summary>
internal sealed record ReplayRequest(QueueDefinition Queue, int Maximum)
{
    public static ReplayRequest Create(IMessageConfigurationProvider provider, string queueName, int? maximum)
    {
        ArgumentException.ThrowIfNullOrEmpty(queueName);
        if (maximum <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum), maximum, "The maximum number of messages to replay must be more than zero.");
        }

        var queue = provider.QueueDefinitions.FirstOrDefault(definition => string.Equals(definition.Name, queueName, StringComparison.Ordinal))
            ?? throw new ArgumentException(
                $"This application does not consume a queue named '{queueName}', so its dead-lettered messages cannot be replayed. " +
                "Pass the name of a queue from ConfigureQueue, not the name of its dead-letter queue.",
                nameof(queueName));

        if (queue.DeadLetter is not { Enabled: true })
        {
            throw new InvalidOperationException(
                $"Queue '{queueName}' has no dead-letter queue, so there are no messages to replay. Call UseDeadLetterQueue " +
                "on the queue to keep the messages that fail for good.");
        }

        return new ReplayRequest(queue, maximum ?? int.MaxValue);
    }
}
