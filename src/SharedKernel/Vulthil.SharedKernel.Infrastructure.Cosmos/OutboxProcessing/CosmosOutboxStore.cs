using System.Net;
using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore;
using Vulthil.SharedKernel.Application.Data;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

namespace Vulthil.SharedKernel.Infrastructure.Cosmos.OutboxProcessing;

/// <summary>
/// Cosmos outbox store. Cosmos DB has no cross-partition transaction, so the relay runs without an ambient
/// transaction (best-effort): it uses the base LINQ fetch and materialized update. Consumers targeting Cosmos at
/// scale should supply an SDK-backed store.
/// </summary>
/// <typeparam name="TContext">The application's Cosmos <see cref="DbContext"/>, which maps the <see cref="OutboxMessage"/> entity.</typeparam>
public class CosmosOutboxStore<TContext>(TContext dbContext, TimeProvider timeProvider)
    : EntityFrameworkOutboxStore<TContext>(dbContext, timeProvider)
    where TContext : DbContext
{
    /// <summary>
    /// Returns <see langword="null"/>: Cosmos DB has no relay-wide transaction, and the base relay unit treats a
    /// <see langword="null"/> transaction as running without one.
    /// </summary>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>Always <see langword="null"/>.</returns>
    protected override Task<IUnitOfWorkTransaction?> BeginTransactionAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IUnitOfWorkTransaction?>(null);

    /// <inheritdoc />
    /// <remarks>
    /// Loads the oldest eligible rows and deletes them one by one. With the ETag that
    /// <see cref="CosmosOutboxModelBuilderExtensions.ApplyCosmosOutbox"/> maps, a row that changed after the load is kept,
    /// because a dead-lettered row can become pending in between (see <see cref="IOutboxDeadLetterStore"/>).
    /// </remarks>
    public override async Task<int> DeleteProcessedAsync(DateTimeOffset processedOlderThanUtc, DateTimeOffset deadLetteredOlderThanUtc, int batchSize, CancellationToken cancellationToken)
    {
        var rows = await OutboxMessages
            .Where(o => o.ProcessedOnUtc != null && o.ProcessedOnUtc < processedOlderThanUtc
                || o.FailedOnUtc != null && o.FailedOnUtc < deadLetteredOlderThanUtc)
            .OrderBy(o => o.OccurredOnUtc)
            .Take(batchSize)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var deleted = 0;
        foreach (var row in rows)
        {
            if (await TryDeleteUnchangedAsync(row, cancellationToken).ConfigureAwait(false))
            {
                deleted++;
            }
        }

        return deleted;
    }

    private async Task<bool> TryDeleteUnchangedAsync(OutboxMessage row, CancellationToken cancellationToken)
    {
        var entry = DbContext.Remove(row);
        try
        {
            await DbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException exception) when (IsChangedOrGone(exception))
        {
            entry.State = EntityState.Detached;
            return false;
        }
    }

    private static bool IsChangedOrGone(DbUpdateException exception) =>
        exception is DbUpdateConcurrencyException
        || exception.InnerException is CosmosException { StatusCode: HttpStatusCode.NotFound };

    /// <inheritdoc />
    /// <remarks>Saves without the ETag check, so the last writer of a row wins.</remarks>
    protected override Task SaveUpdatedMessagesAsync(CancellationToken cancellationToken)
    {
        // Relays can overlap without a row lock. A failed ETag check would stop the save at the first shared row and
        // leave the rest of the batch unrecorded, so those messages would be sent again.
        foreach (var entry in DbContext.ChangeTracker.Entries<OutboxMessage>())
        {
            if (entry.Metadata.GetETagProperty() is { } etag)
            {
                entry.Property(etag.Name).OriginalValue = null;
            }
        }

        return base.SaveUpdatedMessagesAsync(cancellationToken);
    }
}
