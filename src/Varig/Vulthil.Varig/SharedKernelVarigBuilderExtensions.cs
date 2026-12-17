using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Varig;
using Vulthil.SharedKernel.Events;

namespace Vulthil.Varig;

/// <summary>Connects Varig to a Vulthil.SharedKernel application.</summary>
public static class SharedKernelVarigBuilderExtensions
{
    /// <summary>
    /// Registers <see cref="IWorkflowStarter"/>, which starts runs with the unit of work's save, and the domain events
    /// that start or wake workflows.
    /// </summary>
    /// <param name="varig">The Varig builder.</param>
    /// <param name="configure">
    /// Registers the domain events that start workflows, with <see cref="SharedKernelBuilder.StartOn{TDomainEvent, TWorkflow}"/>,
    /// and that wake them, with <see cref="SharedKernelBuilder.WakeOn{TDomainEvent}"/>.
    /// </param>
    /// <returns>The Varig builder, to chain registrations.</returns>
    /// <remarks>
    /// All of them run through the shared outbox, so the application needs the outbox of a <c>DbContext</c>
    /// (<c>EnableOutboxProcessing</c>) and the domain event handlers (<c>AddApplication</c>). A second call adds the
    /// domain events it registers.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="varig"/> is <see langword="null"/>.</exception>
    public static VarigBuilder UseSharedKernel(this VarigBuilder varig, Action<SharedKernelBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(varig);
        var services = varig.Services;
        services.TryAddScoped<IWorkflowStarter, OutboxWorkflowStarter>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDomainEventHandler<WorkflowStartRequested>, WorkflowStartRequestedHandler>());
        configure?.Invoke(new SharedKernelBuilder(services));
        return varig;
    }
}
