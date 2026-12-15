namespace Vulthil.Messaging.RabbitMq.Tests;

/// <summary>
/// Counts the timers that the code under test creates. The code creates its next timer only after the work of the
/// previous one has ended, so a test that waits for timer <c>n + 1</c> knows that run <c>n</c> is done and that the
/// next advance reaches the new timer.
/// </summary>
internal sealed class TimerAwareFakeTimeProvider : FakeTimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<TaskCompletionSource> _timersCreated = [];
    private int _createdCount;

    public Task WaitForTimerAsync(int count)
    {
        lock (_gate)
        {
            return SignalOf(count).Task;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        TaskCompletionSource created;
        lock (_gate)
        {
            created = SignalOf(++_createdCount);
        }

        created.TrySetResult();
        return timer;
    }

    private TaskCompletionSource SignalOf(int count)
    {
        while (_timersCreated.Count < count)
        {
            _timersCreated.Add(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        return _timersCreated[count - 1];
    }
}
