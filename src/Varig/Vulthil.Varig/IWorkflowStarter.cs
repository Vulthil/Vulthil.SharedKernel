using Varig;
using Vulthil.SharedKernel.Outbox;

namespace Vulthil.Varig;

/// <summary>
/// Starts a workflow run with the unit of work's next save, so the run exists only if the application's changes commit.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IWorkflowClient.StartAsync{TWorkflow}"/> stores a run at once, in a transaction of its own. When a command
/// handler saves an order and then starts its workflow that way, a crash between the two leaves an order without a
/// workflow, and a failed save leaves a workflow without an order. <see cref="Start{TWorkflow}"/> adds the run to the
/// shared outbox instead: the unit of work's next save stores it with the order, in the same transaction, and the outbox
/// relay creates the run after the save commits.
/// </para>
/// <para>
/// The run is created a moment after the commit, when the outbox relay dispatches it as a domain event. Like
/// <see cref="IWorkflowClient.StartAsync{TWorkflow}"/>, the relay keeps a stored run with the same id and creates no
/// second one, so a relay that dispatches the row again changes nothing. When the stored run is a run of another
/// workflow, the row fails. A row that fails more often than the outbox allows
/// (<see cref="OutboxProcessingOptions.MaxRetries"/>) stays in the outbox as failed, and no run is created.
/// </para>
/// <para>
/// It needs the outbox of a <c>DbContext</c> (<c>EnableOutboxProcessing</c>) and the domain event handlers
/// (<c>AddApplication</c>). <see cref="SharedKernelVarigBuilderExtensions.UseSharedKernel"/> registers it as a scoped
/// service.
/// </para>
/// </remarks>
public interface IWorkflowStarter
{
    /// <summary>
    /// Adds a new run of a registered workflow to the outbox, to store with the unit of work's next save.
    /// </summary>
    /// <typeparam name="TWorkflow">The workflow to run. It must be registered with <c>AddWorkflow</c>.</typeparam>
    /// <param name="workflowId">The run's id, chosen by the caller, such as an order id.</param>
    /// <param name="input">The run's input. Its type must be the workflow's <c>TInput</c>.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="workflowId"/> is empty or contains <c>':'</c>, which Varig keeps for the ids of child workflows, or
    /// <paramref name="input"/> is not the workflow's input type.
    /// </exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TWorkflow"/> is not registered.</exception>
    void Start<TWorkflow>(string workflowId, object input)
        where TWorkflow : Workflow;
}
