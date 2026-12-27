namespace Vulthil.SharedKernel.Outbox;

/// <summary>
/// Thrown by <see cref="IOutboxRelayUnit.RunStepAsync"/> when the relay unit's transaction ended before its commit, so
/// the unit cannot go on: the work of the steps before this one is gone, and later statements would run outside a
/// transaction.
/// </summary>
/// <remarks>
/// A database can end a transaction because of an error in one statement; a deadlock on MySQL or SQL Server does. A lost
/// connection ends it too. The engine lets this exception leave the unit, so the store abandons it, and then records the
/// failure of the message whose step threw it in a unit of its own. The other messages of the batch are relayed again.
/// </remarks>
public sealed class OutboxTransactionEndedException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="OutboxTransactionEndedException"/> class.
    /// </summary>
    /// <param name="innerException">
    /// The error that ended the transaction or that showed its end, or <see langword="null"/> when the step completed
    /// and only the state of the transaction shows it.
    /// </param>
    public OutboxTransactionEndedException(Exception? innerException)
        : base("The outbox relay transaction ended while this message was dispatched. No message of the batch is marked processed.", innerException)
    {
    }

    /// <summary>
    /// Gets or sets the failure to record for the message whose dispatch threw this exception. The engine sets it.
    /// </summary>
    internal OutboxMessageFailure? Failure { get; set; }
}
