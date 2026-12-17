using Varig.Storage;
using Vulthil.SharedKernel.Events;

namespace Vulthil.Varig;

/// <summary>
/// The outbox row of <see cref="IWorkflowStarter.Start{TWorkflow}"/>: a run that the outbox relay creates after the save
/// that stored the row commits.
/// </summary>
/// <remarks>
/// The outbox stores the type's full name and the run as JSON with the default settings, and reads both back after a
/// deploy, so the name and the shape are stored data.
/// </remarks>
/// <param name="Run">The run, built when the command started it.</param>
internal sealed record WorkflowStartRequested(WorkflowRun Run) : IDomainEvent;
