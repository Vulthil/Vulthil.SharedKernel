namespace Vulthil.Messaging.RabbitMq.Consumers;

/// <summary>
/// The stop state of a consumer worker. It counts the deliveries the worker is handling and admits no new one once the
/// stop began, so the stop waits for exactly the deliveries that started before it: the check and the count change
/// under one lock, so a delivery is either admitted and waited for, or refused. It also carries the two signals of the
/// stop: <see cref="Stopping"/> and <see cref="Deadline"/>.
/// </summary>
internal sealed class DeliveryDrain : IDisposable
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _deadline = new();
    private int _active;
    private bool _stopRequested;

    /// <summary>
    /// Gets a value indicating whether the stop began.
    /// </summary>
    public bool IsStopping
    {
        get
        {
            lock (_gate)
            {
                return _stopRequested;
            }
        }
    }

    /// <summary>
    /// Gets the number of admitted deliveries that have not finished.
    /// </summary>
    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _active;
            }
        }
    }

    /// <summary>
    /// Gets a token that fires after the stop began (see <see cref="SignalStoppingAsync"/>). It ends in-process retry
    /// waits, so a failed delivery does not hold the stop for its back-off.
    /// </summary>
    public CancellationToken Stopping => _stopping.Token;

    /// <summary>
    /// Gets a token that fires at the stop deadline (see <see cref="SignalDeadlineAsync"/>). Every delivery's token is
    /// linked to it, so the handlers that still run are canceled.
    /// </summary>
    public CancellationToken Deadline => _deadline.Token;

    /// <summary>
    /// Admits a delivery, unless the stop began. Call <see cref="Exit"/> when an admitted delivery has finished.
    /// </summary>
    /// <returns><see langword="true"/> when the delivery is admitted; <see langword="false"/> when the stop began.</returns>
    public bool TryEnter()
    {
        lock (_gate)
        {
            if (_stopRequested)
            {
                return false;
            }

            _active++;
            return true;
        }
    }

    /// <summary>
    /// Marks an admitted delivery as finished.
    /// </summary>
    public void Exit()
    {
        lock (_gate)
        {
            _active--;
            if (!_stopRequested || _active > 0)
            {
                return;
            }
        }

        _drained.TrySetResult();
    }

    /// <summary>
    /// Begins the stop, so no delivery is admitted after this. Calling it again changes nothing.
    /// </summary>
    /// <returns>A task that completes when every admitted delivery has finished.</returns>
    public Task BeginStop()
    {
        lock (_gate)
        {
            _stopRequested = true;
            if (_active > 0)
            {
                return _drained.Task;
            }
        }

        _drained.TrySetResult();
        return _drained.Task;
    }

    /// <summary>
    /// Fires <see cref="Stopping"/>.
    /// </summary>
    /// <returns>A task that completes when the callbacks of the token have run.</returns>
    public Task SignalStoppingAsync() => _stopping.CancelAsync();

    /// <summary>
    /// Fires <see cref="Deadline"/>.
    /// </summary>
    /// <returns>A task that completes when the callbacks of the token have run.</returns>
    public Task SignalDeadlineAsync() => _deadline.CancelAsync();

    /// <summary>
    /// Disposes the token sources. Call it only after every admitted delivery has finished, because a delivery links
    /// its own tokens to them.
    /// </summary>
    public void Dispose()
    {
        _stopping.Dispose();
        _deadline.Dispose();
    }
}
