using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Vulthil.Messaging.RabbitMq.HealthChecks;

/// <summary>
/// Reports the readiness of the Vulthil RabbitMQ bus, transitioning to <see cref="HealthStatus.Healthy"/>
/// after <see cref="RabbitMqBus"/>.<c>StartAsync</c> completes successfully.
/// </summary>
/// <remarks>
/// A started bus is reported as <see cref="HealthStatus.Unhealthy"/> while a consumer channel is closed and its worker
/// waits to consume again (see <see cref="RabbitMqConsumerChannelStatus"/>): the queue then gets fewer consumers than
/// the bus configured, or none, and only a connection recovery or a restart of the process changes that.
/// </remarks>
internal sealed class RabbitMqBusHealthCheck : IHealthCheck
{
    private readonly RabbitMqBusStartupStatus _status;
    private readonly RabbitMqConsumerChannelStatus _channels;

    public RabbitMqBusHealthCheck(RabbitMqBusStartupStatus status, RabbitMqConsumerChannelStatus channels)
    {
        _status = status;
        _channels = channels;
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!_status.Ready.IsCompletedSuccessfully)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("RabbitMQ bus is starting."));
        }

        var closedChannels = _channels.GetClosedChannels();
        if (closedChannels.Count == 0)
        {
            return Task.FromResult(HealthCheckResult.Healthy("RabbitMQ bus started."));
        }

        var channels = string.Join(", ", closedChannels
            .OrderBy(static channel => channel.Queue, StringComparer.Ordinal)
            .ThenBy(static channel => channel.ChannelIndex)
            .Select(static channel => $"queue '{channel.Queue}' channel {channel.ChannelIndex}"));
        return Task.FromResult(HealthCheckResult.Unhealthy(
            $"RabbitMQ bus started, but these consumer channels are closed and consume nothing until a connection recovery opens them again: {channels}. Restart the process if they stay closed."));
    }
}
