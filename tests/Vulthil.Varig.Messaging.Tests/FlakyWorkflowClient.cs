using Varig;

namespace Vulthil.Varig.Messaging.Tests;

/// <summary>
/// The workflow client of a test host that counts the events it receives and fails a set number of them, as a store that
/// is down for a while does.
/// </summary>
internal sealed class FlakyWorkflowClient(Func<IWorkflowClient> inner) : IWorkflowClient
{
    private int _failuresLeft;
    private int _receiveCalls;

    public int ReceiveCalls => Volatile.Read(ref _receiveCalls);

    public void FailNextReceives(int count) => Volatile.Write(ref _failuresLeft, count);

    public Task<int> ReceiveEventAsync<TEvent>(TEvent workflowEvent, string? messageId, CancellationToken cancellationToken = default)
        where TEvent : class
    {
        Interlocked.Increment(ref _receiveCalls);
        if (Interlocked.Decrement(ref _failuresLeft) >= 0)
        {
            throw new InvalidOperationException("The store is down.");
        }

        return inner().ReceiveEventAsync(workflowEvent, messageId, cancellationToken);
    }

    public Task<WorkflowRun> StartAsync<TWorkflow>(string workflowId, object input, CancellationToken cancellationToken = default)
        where TWorkflow : Workflow =>
        inner().StartAsync<TWorkflow>(workflowId, input, cancellationToken);

    public Task<WorkflowRun> StartRunAsync(WorkflowRun run, CancellationToken cancellationToken = default) =>
        inner().StartRunAsync(run, cancellationToken);

    public Task<int> PublishEventAsync<TEvent>(string correlationKey, TEvent workflowEvent, CancellationToken cancellationToken = default)
        where TEvent : class =>
        inner().PublishEventAsync(correlationKey, workflowEvent, cancellationToken);

    public Task<bool> CancelAsync(string workflowId, string? reason = null, CancellationToken cancellationToken = default) =>
        inner().CancelAsync(workflowId, reason, cancellationToken);

    public Task<bool> DeleteRunAsync(string workflowId, CancellationToken cancellationToken = default) =>
        inner().DeleteRunAsync(workflowId, cancellationToken);

    public Task<WorkflowRun?> GetRunAsync(string workflowId, CancellationToken cancellationToken = default) =>
        inner().GetRunAsync(workflowId, cancellationToken);

    public Task<TResult> GetResultAsync<TResult>(string workflowId, CancellationToken cancellationToken = default) =>
        inner().GetResultAsync<TResult>(workflowId, cancellationToken);
}
