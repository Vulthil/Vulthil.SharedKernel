using System.Collections.Concurrent;

namespace Vulthil.Messaging.RabbitMq.HealthChecks;

/// <summary>
/// Tracks the consumer channels that are closed while their worker waits to consume again, so the health check can
/// report them. Only a connection recovery opens such a channel again: while the connection stays up, the channel
/// consumes nothing until the process restarts.
/// </summary>
internal sealed class RabbitMqConsumerChannelStatus
{
    private readonly ConcurrentDictionary<(string Queue, int ChannelIndex), byte> _closedChannels = new();

    /// <summary>
    /// Returns the closed channels, each by its queue and its channel index.
    /// </summary>
    public IReadOnlyCollection<(string Queue, int ChannelIndex)> GetClosedChannels() => [.. _closedChannels.Keys];

    public void ReportClosed(string queue, int channelIndex) => _closedChannels.TryAdd((queue, channelIndex), 0);

    public void ReportOpen(string queue, int channelIndex) => _closedChannels.TryRemove((queue, channelIndex), out _);
}
