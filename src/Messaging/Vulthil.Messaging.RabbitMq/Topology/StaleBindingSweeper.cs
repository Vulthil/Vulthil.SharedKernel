using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Vulthil.Messaging.RabbitMq.Logging;
using Vulthil.Messaging.RabbitMq.Management;

namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// Checks the queues of one bus start once per interval and removes the bindings into them that the bus no longer
/// declares (see <see cref="StaleBindings"/>). A failed check is logged and runs again after the next interval: the
/// cleanup must never stop the bus or make it unhealthy, because the bus consumes correctly without it.
/// </summary>
internal sealed class StaleBindingSweeper : IAsyncDisposable
{
    private readonly IReadOnlyList<ConsumedQueue> _queues;
    private readonly IConnection _connection;
    private readonly RabbitMqManagementClient _managementClient;
    private readonly TimeSpan _interval;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<StaleBindingSweeper> _logger;
    private readonly HashSet<string> _queuesWithoutConsumerDetails = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private Task _run = Task.CompletedTask;
    private int _disposed;

    public StaleBindingSweeper(
        IReadOnlyList<ConsumedQueue> queues,
        IConnection connection,
        RabbitMqManagementClient managementClient,
        TimeSpan interval,
        TimeProvider timeProvider,
        ILogger<StaleBindingSweeper> logger)
    {
        _queues = queues;
        _connection = connection;
        _managementClient = managementClient;
        _interval = interval;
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
                    MessagingLog.StaleBindingCheckFailed(_logger, exception, queue.Topology.QueueName);
                }
            }
        }
    }

    /// <remarks>
    /// The check declares the queue's bindings again first, because a process with another topology can have removed
    /// one of them before this process started; without that, the binding would stay missing after the deploy ends.
    /// </remarks>
    internal async Task CheckAsync(ConsumedQueue queue, CancellationToken cancellationToken)
    {
        var topology = queue.Topology;
        using var channel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await topology.DeclareBindingsAsync(channel, cancellationToken).ConfigureAwait(false);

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
            MessagingLog.StaleBindingCheckSkipped(_logger, topology.QueueName);
            return;
        }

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
            await Task.Delay(_interval, _timeProvider, stoppingToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
