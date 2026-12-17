using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Vulthil.Messaging.RabbitMq.Logging;
using Vulthil.Messaging.RabbitMq.Management;

namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// Checks the queues of one bus start once per interval. When every consumer of a queue runs this process's topology, it
/// re-creates a queue or a queue exchange that exists with other settings (see <see cref="QueueRecreator"/>) and
/// removes the bindings into the queue that the bus no longer declares (see <see cref="StaleBindings"/>), as the
/// options ask. A failed check is logged and runs again after the next interval: the check must never stop the bus or
/// make it unhealthy, because the bus consumes correctly without it.
/// </summary>
internal sealed class TopologyCheck : IAsyncDisposable
{
    private readonly IReadOnlyList<ConsumedQueue> _queues;
    private readonly IConnection _connection;
    private readonly RabbitMqManagementClient _managementClient;
    private readonly TopologyCheckSettings _settings;
    private readonly QueueRecreator _recreator;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly HashSet<string> _queuesWithoutConsumerDetails = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private Task _run = Task.CompletedTask;
    private int _disposed;

    public TopologyCheck(
        IReadOnlyList<ConsumedQueue> queues,
        IConnection connection,
        RabbitMqManagementClient managementClient,
        TopologyCheckSettings settings,
        TimeProvider timeProvider,
        ILogger logger)
    {
        _queues = queues;
        _connection = connection;
        _managementClient = managementClient;
        _settings = settings;
        _recreator = new QueueRecreator(connection, managementClient, timeProvider, logger);
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public void Start() => _run = RunAsync(_stopping.Token);

    /// <remarks>
    /// Stops the checks and waits for a running one to end. The token source is disposed only after that, so no timer
    /// or request still holds a registration on it.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stopping.Dispose();
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        while (await TryDelayAsync(stoppingToken).ConfigureAwait(false))
        {
            foreach (var queue in _queues)
            {
                try
                {
                    await CheckAsync(queue, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    MessagingLog.TopologyCheckFailed(_logger, exception, queue.Topology.QueueName);
                }
            }
        }
    }

    /// <remarks>
    /// The check declares the queue's bindings again first, because a process with another topology can have removed
    /// one of them before this process started; without that, the binding would stay missing after the deploy ends. It
    /// does not while a holding queue shows that a re-create is under way, because the re-create declares them itself
    /// once the queue and its exchange exist again.
    /// </remarks>
    internal async Task CheckAsync(ConsumedQueue queue, CancellationToken cancellationToken)
    {
        var topology = queue.Topology;
        var recreate = _settings.RecreateChangedQueues && !topology.IsExclusive;
        var holdingQueueExists = recreate
            && await _managementClient.GetQueueAsync(topology.HoldingQueueName, cancellationToken).ConfigureAwait(false) is not null;

        using var channel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!holdingQueueExists)
        {
            await topology.DeclareBindingsAsync(channel, cancellationToken).ConfigureAwait(false);
        }

        var consumerTags = await _managementClient.GetConsumerTagsAsync(topology.QueueName, cancellationToken).ConfigureAwait(false);
        if (consumerTags is null)
        {
            if (_queuesWithoutConsumerDetails.Add(topology.QueueName))
            {
                MessagingLog.ConsumerDetailsUnavailable(_logger, topology.QueueName);
            }

            return;
        }

        // The live count is read after the list, so a consumer that starts between the two reads raises the count above
        // the list and the check skips the queue.
        var queueState = await channel.QueueDeclarePassiveAsync(topology.QueueName, cancellationToken).ConfigureAwait(false);
        if (!StaleBindings.ConsumersAgree(consumerTags, queueState.ConsumerCount, queue.OwnConsumerTags, topology.Fingerprint))
        {
            MessagingLog.TopologyCheckSkipped(_logger, topology.QueueName);
            return;
        }

        if (recreate
            && (holdingQueueExists || topology.Drift.ExchangeDiffers || topology.Drift.QueueDiffers)
            && !await _recreator.TryRecreateAsync(topology, holdingQueueExists, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (_settings.RemoveStaleBindings)
        {
            await RemoveStaleBindingsAsync(topology, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RemoveStaleBindingsAsync(RabbitMqQueueTopology topology, CancellationToken cancellationToken)
    {
        var liveBindings = await _managementClient.GetBindingsIntoAsync(topology.QueueName, cancellationToken).ConfigureAwait(false);
        foreach (var binding in StaleBindings.Find(liveBindings, topology.Bindings))
        {
            await _managementClient.DeleteBindingAsync(binding, cancellationToken).ConfigureAwait(false);
            MessagingLog.StaleBindingRemoved(_logger, topology.QueueName, binding.Source, binding.DestinationType, binding.Destination, binding.RoutingKey);
        }
    }

    private async Task<bool> TryDelayAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(_settings.Interval, _timeProvider, stoppingToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
