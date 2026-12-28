using Microsoft.Extensions.DependencyInjection;
using Varig;
using Vulthil.SharedKernel.Events;

namespace Vulthil.Varig;

/// <summary>Registers the domain events that start or wake workflows.</summary>
public sealed class SharedKernelBuilder
{
    private readonly IServiceCollection _services;

    internal SharedKernelBuilder(IServiceCollection services) => _services = services;

    /// <summary>
    /// Starts a run of <typeparamref name="TWorkflow"/> for each <typeparamref name="TDomainEvent"/>, after the save that
    /// raised the event commits.
    /// </summary>
    /// <typeparam name="TDomainEvent">The domain event that starts the run.</typeparam>
    /// <typeparam name="TWorkflow">The workflow to run. It must be registered with <c>AddWorkflow</c>.</typeparam>
    /// <param name="workflowId">
    /// Gives the run's id for an event. The same event must give the same id, because the outbox can dispatch an event
    /// again: the start keeps a stored run with the same id and creates no second one.
    /// </param>
    /// <param name="input">Gives the run's input for an event. Its type must be the workflow's <c>TInput</c>.</param>
    /// <returns>The builder, to chain registrations.</returns>
    /// <remarks>
    /// The registration adds a domain event handler that calls <see cref="IWorkflowClient.StartAsync{TWorkflow}"/>. The
    /// outbox dispatches a domain event after the save that raised it commits, so the run exists only if the save did.
    /// Each call adds one handler, so one event can start several workflows. The run does not get the event itself. For a
    /// workflow that also waits for the event, register the event with Varig's <c>StartOnEvent</c> and with
    /// <see cref="WakeOn{TDomainEvent}"/> instead.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="workflowId"/> or <paramref name="input"/> is <see langword="null"/>.</exception>
    public SharedKernelBuilder StartOn<TDomainEvent, TWorkflow>(Func<TDomainEvent, string> workflowId, Func<TDomainEvent, object> input)
        where TDomainEvent : IDomainEvent
        where TWorkflow : Workflow
    {
        ArgumentNullException.ThrowIfNull(workflowId);
        ArgumentNullException.ThrowIfNull(input);
        _services.AddScoped<IDomainEventHandler<TDomainEvent>>(provider =>
            new DomainEventWorkflowStart<TDomainEvent, TWorkflow>(provider.GetRequiredService<IWorkflowClient>(), workflowId, input));
        return this;
    }

    /// <summary>
    /// Gives each <typeparamref name="TDomainEvent"/> to the workflows that wait for it, after the save that raised the
    /// event commits.
    /// </summary>
    /// <typeparam name="TDomainEvent">
    /// The domain event that wakes the workflows. Varig needs it registered with <c>AddEvent</c> and a correlation key
    /// selector, which finds the waiting workflows.
    /// </typeparam>
    /// <param name="eventId">
    /// Gives the event's own id, such as the id of the payment it reports. It must be unique per event and the same each
    /// time the outbox dispatches the event: Varig derives the stored event's id from it, so an event that the outbox
    /// dispatches again wakes no second wait.
    /// </param>
    /// <returns>The builder, to chain registrations.</returns>
    /// <remarks>
    /// The registration adds a domain event handler that calls <see cref="IWorkflowClient.ReceiveEventAsync{TEvent}"/>.
    /// An event published after a run was created and not yet used by the run reaches the run, so an event that comes
    /// before the workflow waits for it is kept. A malformed event, with a <see langword="null"/> correlation key, fails
    /// the handler, so the outbox tries it again and then keeps it as failed. An event that is registered with Varig's
    /// <c>StartOnEvent</c> also starts its workflow, when no run has the id yet.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="eventId"/> is <see langword="null"/>.</exception>
    public SharedKernelBuilder WakeOn<TDomainEvent>(Func<TDomainEvent, string> eventId)
        where TDomainEvent : class, IDomainEvent
    {
        ArgumentNullException.ThrowIfNull(eventId);
        _services.AddScoped<IDomainEventHandler<TDomainEvent>>(provider =>
            new DomainEventWorkflowWake<TDomainEvent>(provider.GetRequiredService<IWorkflowClient>(), eventId));
        return this;
    }
}
