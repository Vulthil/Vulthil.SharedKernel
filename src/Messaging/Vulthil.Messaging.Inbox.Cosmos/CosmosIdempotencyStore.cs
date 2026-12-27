using System.Net;
using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Inbox.EntityFrameworkCore;

namespace Vulthil.Messaging.Inbox.Cosmos;

/// <summary>
/// An <see cref="IIdempotencyStore"/> backed by the Azure Cosmos DB EF Core provider. Cosmos has no
/// cross-partition transaction, so it cannot enlist the consumer's writes and the idempotency marker in one
/// atomic unit. This store therefore provides <b>effectively-once</b> processing: best-effort deduplication that
/// relies on the consumer's business writes being idempotent for the (rare) interleavings the marker cannot guard.
/// </summary>
/// <remarks>
/// Deduplication uses a point read on the marker id (which is also the partition key), the cheapest and most
/// reliable existence check in Cosmos; a concurrent duplicate is detected by the resulting insert conflict.
/// </remarks>
/// <typeparam name="TContext">The application's Cosmos <see cref="DbContext"/> type, which must expose the inbox set.</typeparam>
internal sealed class CosmosIdempotencyStore<TContext>(TContext dbContext, TimeProvider timeProvider)
    : IIdempotencyStore, IInboxRetentionStore
    where TContext : DbContext, ISaveInboxMessages
{
    public async Task<int> DeleteProcessedAsync(DateTimeOffset olderThanUtc, int batchSize, CancellationToken cancellationToken)
    {
        var markers = await dbContext.InboxMessages
            .Where(marker => marker.ProcessedOnUtc < olderThanUtc)
            .Take(batchSize)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var deleted = 0;
        foreach (var marker in markers)
        {
            if (await TryDeleteAsync(marker, cancellationToken).ConfigureAwait(false))
            {
                deleted++;
            }
        }

        return deleted;
    }

    /// <summary>
    /// Deletes one marker and returns whether this call deleted it. A marker that is already gone is skipped, because an
    /// overlapping sweep can delete it after this sweep loaded it.
    /// </summary>
    /// <remarks>
    /// The Cosmos EF Core provider writes the documents of one save one by one and stops at the first failure. The change
    /// tracker then still holds every entry as deleted, also the entries whose documents are already removed, so a save of
    /// several markers cannot tell which ones it deleted. One save per marker keeps the count exact.
    /// </remarks>
    private async Task<bool> TryDeleteAsync(InboxMessage marker, CancellationToken cancellationToken)
    {
        var entry = dbContext.InboxMessages.Remove(marker);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException exception) when (IsChangedOrGone(exception))
        {
            entry.State = EntityState.Detached;
            return false;
        }
    }

    public async Task<bool> ProcessAsync(string idempotencyKey, IMessageContext context, Func<Task> process, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(idempotencyKey);
        ArgumentNullException.ThrowIfNull(process);

        if (await HasProcessedAsync(idempotencyKey, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await process().ConfigureAwait(false);

        dbContext.InboxMessages.Add(new InboxMessage
        {
            MessageId = idempotencyKey,
            ProcessedOnUtc = timeProvider.GetUtcNow()
        });

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException exception) when (IsConflict(exception))
        {
            return false;
        }
    }

    public async Task<bool> HasProcessedAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        await dbContext.InboxMessages.FindAsync([idempotencyKey], cancellationToken).ConfigureAwait(false) is not null;

    private static bool IsConflict(DbUpdateException exception) =>
        exception.InnerException is CosmosException { StatusCode: HttpStatusCode.Conflict };

    /// <summary>
    /// The Cosmos EF Core provider reports a delete of a missing document as a plain <see cref="DbUpdateException"/> around
    /// a 404. It throws <see cref="DbUpdateConcurrencyException"/> only for a failed ETag check, which needs a mapping with
    /// an ETag.
    /// </summary>
    private static bool IsChangedOrGone(DbUpdateException exception) =>
        exception is DbUpdateConcurrencyException
        || exception.InnerException is CosmosException { StatusCode: HttpStatusCode.NotFound };
}
