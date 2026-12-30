namespace Vulthil.Messaging.TestHarness;

/// <summary>
/// Holds the messages that have a delivery time until the application's <see cref="TimeProvider"/> reaches it, as the
/// broker does, and then delivers them one at a time, the earliest delivery time first and equal times in the order of
/// their publishes.
/// </summary>
/// <remarks>
/// One timer waits for the earliest message. On a fake clock the timer runs inside the call that moves the clock, so a
/// delivery that never waits is complete when that call returns; <see cref="WaitForDueAsync"/> waits for any other.
/// </remarks>
internal sealed class DelayedDeliveries(TimeProvider timeProvider) : IDisposable
{
    // A timer accepts at most 2^32 - 2 milliseconds, a little more than 49 days.
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromDays(49);

    private readonly Lock _gate = new();
    private readonly PriorityQueue<Func<DeliveryFailures, CancellationToken, Task>, (DateTimeOffset DeliveryTime, long Sequence)> _waiting = new();
    private readonly List<Exception> _failures = [];
    private CancellationTokenSource _deliveryEnd = new();
    private long _sequence;
    private bool _paused;
    private ITimer? _timer;

    // Set while due messages are being delivered; completes when that ends.
    private TaskCompletionSource? _delivering;

    /// <summary>
    /// Delivers the message now, or holds it when <paramref name="deliveryTime"/> is in the future. The publish of a held
    /// message is complete, as on the broker, so its token no longer ends the delivery.
    /// </summary>
    public Task DeliverAsync(DateTimeOffset? deliveryTime, Func<DeliveryFailures, CancellationToken, Task> deliver, CancellationToken cancellationToken)
    {
        if (deliveryTime is not { } time || time <= timeProvider.GetUtcNow())
        {
            return DeliveryFailures.RunAsync(failures => deliver(failures, cancellationToken), cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        lock (_gate)
        {
            _waiting.Enqueue(deliver, (time, _sequence++));
        }

        DeliverDue();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Waits until every message whose delivery time has come is delivered, and throws what failed in the deliveries
    /// since the last call. A paused harness delivers nothing, so the due messages stay.
    /// </summary>
    public async Task WaitForDueAsync(CancellationToken cancellationToken)
    {
        DeliverDue();
        while (RunningDeliveries() is { } delivering)
        {
            await delivering.WaitAsync(cancellationToken).ConfigureAwait(false);
            DeliverDue();
        }

        ThrowFailures();
    }

    /// <summary>
    /// Starts no more deliveries, and waits for the one that runs until <paramref name="stopDeadline"/> fires.
    /// </summary>
    public async Task PauseAsync(CancellationToken stopDeadline)
    {
        Task? delivering;
        lock (_gate)
        {
            _paused = true;
            delivering = _delivering?.Task;
        }

        if (delivering is not null)
        {
            await delivering.WaitAsync(stopDeadline).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Delivers again, beginning with the messages that became due during the pause.
    /// </summary>
    public void Resume()
    {
        lock (_gate)
        {
            _paused = false;
        }

        DeliverDue();
    }

    /// <summary>
    /// Drops every message that waits, and cancels the delivery that runs and waits for its end.
    /// </summary>
    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        Task? delivering;
        CancellationTokenSource deliveryEnd;
        lock (_gate)
        {
            _waiting.Clear();
            delivering = _delivering?.Task;
            deliveryEnd = _deliveryEnd;
            _deliveryEnd = new CancellationTokenSource();
        }

        await deliveryEnd.CancelAsync().ConfigureAwait(false);
        if (delivering is not null)
        {
            await delivering.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        deliveryEnd.Dispose();
        lock (_gate)
        {
            // The canceled delivery can publish another delayed message before it ends.
            _waiting.Clear();
            _failures.Clear();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _paused = true;
            _waiting.Clear();
            _timer?.Dispose();
            _deliveryEnd.Dispose();
        }
    }

    /// <summary>
    /// Starts to deliver the messages that are due, or sets the timer to the earliest one that is not.
    /// </summary>
    /// <remarks>
    /// The clock can move after it is read and before the timer is set, and the timer then counts from the moved clock, so
    /// the clock is read again. It is never read under the lock, because a fake clock can run timers inside the read.
    /// </remarks>
    private void DeliverDue()
    {
        while (true)
        {
            var now = timeProvider.GetUtcNow();
            TaskCompletionSource? delivering = null;
            DateTimeOffset earliest;
            lock (_gate)
            {
                if (_paused || _delivering is not null || !_waiting.TryPeek(out _, out var next))
                {
                    return;
                }

                earliest = next.DeliveryTime;
                if (earliest <= now)
                {
                    delivering = _delivering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                else
                {
                    SetTimer(earliest - now);
                }
            }

            if (delivering is not null)
            {
                _ = DeliverUntilNoneIsDueAsync(delivering);
                return;
            }

            if (earliest > timeProvider.GetUtcNow())
            {
                return;
            }
        }
    }

    private async Task DeliverUntilNoneIsDueAsync(TaskCompletionSource delivering)
    {
        while (TakeDue() is { } due)
        {
            try
            {
                // This can run inside another delivery, which published the message or moved the clock, but what its
                // stubs throw belongs to the next wait.
                var thrown = await DeliveryFailures.CollectOutermostAsync(
                    failures => due.Deliver(failures, due.DeliveryEnd),
                    due.DeliveryEnd).ConfigureAwait(false);
                lock (_gate)
                {
                    _failures.AddRange(thrown);
                }
            }
            catch (OperationCanceledException) when (due.DeliveryEnd.IsCancellationRequested)
            {
                // Only a reset cancels a delivery, and a reset also drops its failures.
            }
        }

        delivering.SetResult();
        DeliverDue();
    }

    /// <summary>
    /// Takes the next message that is due, or ends the run of deliveries when none is.
    /// </summary>
    private (Func<DeliveryFailures, CancellationToken, Task> Deliver, CancellationToken DeliveryEnd)? TakeDue()
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (_paused || !_waiting.TryPeek(out var deliver, out var next) || next.DeliveryTime > now)
            {
                _delivering = null;
                return null;
            }

            _waiting.Dequeue();
            return (deliver, _deliveryEnd.Token);
        }
    }

    /// <remarks>
    /// The delay rounds up to a whole millisecond, because a timer cuts the rest off and would run too early.
    /// </remarks>
    private void SetTimer(TimeSpan delay)
    {
        _timer ??= CreateTimer();
        var due = TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds));
        _timer.Change(due < MaxTimerDelay ? due : MaxTimerDelay, Timeout.InfiniteTimeSpan);
    }

    /// <remarks>
    /// The timer outlives the publish that creates it, so it does not take that publish's execution context, which can
    /// hold an activity or a transaction that is over when the timer runs.
    /// </remarks>
    private ITimer CreateTimer()
    {
        using var suppressed = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        return timeProvider.CreateTimer(static state => ((DelayedDeliveries)state!).DeliverDue(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private Task? RunningDeliveries()
    {
        lock (_gate)
        {
            return _delivering?.Task;
        }
    }

    private void ThrowFailures()
    {
        Exception[] failures;
        lock (_gate)
        {
            failures = [.. _failures];
            _failures.Clear();
        }

        DeliveryFailures.Throw(failures);
    }
}
