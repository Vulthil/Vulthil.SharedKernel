using System.Collections.Concurrent;

namespace Vulthil.Messaging.RabbitMq.HealthChecks;

/// <summary>
/// Tracks the consumer channels that the broker closed while the connection stayed up, so the health check can report
/// them. Only a connection recovery opens such a channel again: until then, or until the process restarts, the channel
/// consumes nothing.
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
