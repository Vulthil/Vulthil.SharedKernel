using System.Runtime.ExceptionServices;

namespace Vulthil.Messaging.TestHarness;

/// <summary>
/// Keeps the exceptions of the stubs that a delivery runs. On a broker a stub is another service, which cannot stop the
/// delivery, so its exception waits here until the delivery is complete.
/// </summary>
/// <remarks>
/// A consumer or a stub can publish, send, request, or replay during a delivery. A broker does not tell it what the stubs of
/// that call do, so their exceptions go to the outermost delivery that still runs, and its caller gets them. A call that
/// nobody waited for can outlive the delivery around it, and then throws the later exceptions itself.
/// </remarks>
internal sealed class DeliveryFailures
{
    private static readonly AsyncLocal<DeliveryFailures?> _current = new();

    private readonly Lock _gate = new();
    private readonly DeliveryFailures? _outer;
    private readonly List<Exception> _exceptions = [];
    private bool _complete;

    private DeliveryFailures(DeliveryFailures? outer) => _outer = outer;

    public void Add(Exception exception) => TryAdd(exception);

    /// <summary>
    /// Runs <paramref name="deliver"/> to its end, and then throws what ended it early and what its stubs threw, except what
    /// a delivery around this one throws.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="deliveryEnd"/> ended the delivery. What a stub threw
    /// before that is the inner exception.</exception>
    public static async Task RunAsync(Func<DeliveryFailures, Task> deliver, CancellationToken deliveryEnd)
        => Throw(await new DeliveryFailures(_current.Value).CollectAsync(deliver, deliveryEnd).ConfigureAwait(false));

    /// <inheritdoc cref="RunAsync(Func{DeliveryFailures, Task}, CancellationToken)"/>
    public static async Task<T> RunAsync<T>(Func<DeliveryFailures, Task<T>> deliver, CancellationToken deliveryEnd)
    {
        T result = default!;
        await RunAsync(async failures => { result = await deliver(failures).ConfigureAwait(false); }, deliveryEnd).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Runs <paramref name="deliver"/> to its end as an outermost delivery, also when the caller runs inside another one, and
    /// returns what its stubs threw and what ended it early.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="deliveryEnd"/> ended the delivery.</exception>
    public static Task<IReadOnlyList<Exception>> CollectOutermostAsync(Func<DeliveryFailures, Task> deliver, CancellationToken deliveryEnd)
        => new DeliveryFailures(outer: null).CollectAsync(deliver, deliveryEnd);

    /// <summary>
    /// Throws a single exception itself, with its stack, and several in one <see cref="AggregateException"/>.
    /// </summary>
    public static void Throw(IReadOnlyList<Exception> exceptions)
    {
        if (exceptions.Count > 0)
        {
            ExceptionDispatchInfo.Throw(Combine(exceptions));
        }
    }

    private async Task<IReadOnlyList<Exception>> CollectAsync(Func<DeliveryFailures, Task> deliver, CancellationToken deliveryEnd)
    {
        // The runtime restores the value for the caller when this async method returns, so only deliver sees it.
        _current.Value = this;
        try
        {
            await deliver(this).ConfigureAwait(false);
            return Complete();
        }
        catch (OperationCanceledException canceled) when (deliveryEnd.IsCancellationRequested)
        {
            var exceptions = Complete();
            if (exceptions.Count == 0)
            {
                throw;
            }

            throw new OperationCanceledException(canceled.Message, Combine(exceptions), deliveryEnd);
        }
        catch (Exception exception)
        {
            return [.. Complete(), exception];
        }
    }

    private bool TryAdd(Exception exception)
    {
        if (_outer?.TryAdd(exception) == true)
        {
            return true;
        }

        lock (_gate)
        {
            if (_complete)
            {
                return false;
            }

            _exceptions.Add(exception);
            return true;
        }
    }

    private List<Exception> Complete()
    {
        lock (_gate)
        {
            _complete = true;
            return _exceptions;
        }
    }

    private static Exception Combine(IReadOnlyList<Exception> exceptions)
        => exceptions.Count == 1 ? exceptions[0] : new AggregateException(exceptions);
}
