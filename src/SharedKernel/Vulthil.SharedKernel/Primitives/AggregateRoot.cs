using Vulthil.SharedKernel.Events;

namespace Vulthil.SharedKernel.Primitives;

/// <summary>
/// Base class for aggregate roots that track and raise domain events.
/// </summary>
/// <typeparam name="TId">The type of the aggregate identifier.</typeparam>
public abstract class AggregateRoot<TId> : Entity<TId>, IAggregateRoot
    where TId : notnull
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AggregateRoot{TId}"/> class with the specified identifier.
    /// </summary>
    /// <param name="id">The unique identifier for this aggregate root.</param>
    protected AggregateRoot(TId id) : base(id) { }

    private readonly List<IDomainEvent> _domainEvents = [];

    // The property returns a copy, not a live view: callers read the events and then call ClearDomainEvents, and a
    // live view would be empty by the time they use it.
#pragma warning disable S2365 // Properties should not make collection or array copies
    /// <inheritdoc />
    public IReadOnlyCollection<IDomainEvent> DomainEvents => [.. _domainEvents];
#pragma warning restore S2365 // Properties should not make collection or array copies

    /// <inheritdoc />
    public void ClearDomainEvents() => _domainEvents.Clear();

    /// <summary>
    /// Raises a domain event from within the aggregate, adding it to the pending events collection.
    /// </summary>
    /// <param name="domainEvent">The domain event to raise.</param>
    protected void Raise(IDomainEvent domainEvent) => _domainEvents.Add(domainEvent);
}
