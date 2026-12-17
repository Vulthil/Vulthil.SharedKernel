namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// Records that the broker refused the declare of a queue or of its own exchange because it exists with other
/// settings, so the bus consumes it as it is until it re-creates it. The declare at start and a declare after a
/// broker cancel set the flags; the topology check reads and clears them on another thread.
/// </summary>
internal sealed class RabbitMqSettingsDrift
{
    private volatile bool _exchangeDiffers;
    private volatile bool _queueDiffers;

    public bool ExchangeDiffers => _exchangeDiffers;

    public bool QueueDiffers => _queueDiffers;

    public void MarkExchange() => _exchangeDiffers = true;

    public void MarkQueue() => _queueDiffers = true;

    public void Clear()
    {
        _exchangeDiffers = false;
        _queueDiffers = false;
    }
}
