using System.Runtime.ExceptionServices;

namespace Vulthil.Messaging.TestHarness;

/// <summary>
/// Keeps the exceptions of the stubs that a delivery runs. On a broker a stub is another service, which cannot stop the
/// delivery, so its exception waits here until the delivery is complete.
/// </summary>
internal sealed class DeliveryFailures
{
    private readonly List<Exception> _exceptions = [];

    public IReadOnlyList<Exception> Exceptions => _exceptions;

    public void Add(Exception exception) => _exceptions.Add(exception);

    /// <summary>
    /// Runs <paramref name="deliver"/> to its end, and then throws what it kept and what ended it early.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="deliveryEnd"/> ended the delivery. What a stub threw
    /// before that is the inner exception.</exception>
    public static async Task ThrowAfterAsync(Func<DeliveryFailures, Task> deliver, CancellationToken deliveryEnd)
    {
        var failures = new DeliveryFailures();
        try
        {
            await deliver(failures).ConfigureAwait(false);
        }
        catch (OperationCanceledException canceled) when (deliveryEnd.IsCancellationRequested && failures._exceptions.Count > 0)
        {
            throw new OperationCanceledException(canceled.Message, Combine(failures._exceptions), deliveryEnd);
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }

        Throw(failures._exceptions);
    }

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

    private static Exception Combine(IReadOnlyList<Exception> exceptions)
        => exceptions.Count == 1 ? exceptions[0] : new AggregateException(exceptions);
}
