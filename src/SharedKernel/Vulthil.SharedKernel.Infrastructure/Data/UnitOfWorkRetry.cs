using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vulthil.SharedKernel.Application.Data;

namespace Vulthil.SharedKernel.Infrastructure.Data;

/// <summary>
/// The transaction loop and change-tracker rules every unit of work in this package shares. A retry runs the operation
/// from a clean change tracker, so it cannot repeat changes made before the call and throws instead of dropping them.
/// An attempt that does not commit clears the change trackers of the contexts whose transaction it rolls back.
/// </summary>
internal static class UnitOfWorkRetry
{
    public static Task<TResult> ExecuteAsync<TResult>(
        IReadOnlyList<DbContext> contexts,
        IExecutionStrategy strategy,
        Func<CancellationToken, Task<IUnitOfWorkTransaction>> beginTransaction,
        Action prepareRetry,
        Func<CancellationToken, Task<TResult>> operation,
        Func<TResult, bool> shouldCommit,
        CancellationToken cancellationToken)
    {
        var isRetry = false;
        return strategy.ExecuteAsync(
            async token =>
            {
                // Only a retry starts clean: the first attempt saves what the caller changed before the call.
                if (isRetry)
                {
                    prepareRetry();
                }

                isRetry = true;
                var transaction = await beginTransaction(token).ConfigureAwait(false);
                await using var _ = transaction.ConfigureAwait(false);

                // A context whose provider has no transactions (for example Cosmos DB) is not among them: nothing of it
                // is rolled back, so its change tracker still matches its database.
                var contextsInTransaction = contexts.Where(static context => context.Database.CurrentTransaction is not null).ToList();
                var isCommitted = false;
                try
                {
                    var result = await operation(token).ConfigureAwait(false);
                    if (shouldCommit(result))
                    {
                        await transaction.CommitAsync(token).ConfigureAwait(false);
                        isCommitted = true;
                    }
                    else
                    {
                        await transaction.RollbackAsync(token).ConfigureAwait(false);
                    }

                    return result;
                }
                finally
                {
                    // A rollback leaves the change tracker as it was: pending changes would go out with the next save,
                    // and saved entities would look stored although their rows are gone.
                    if (!isCommitted)
                    {
                        ClearChangeTrackers(contextsInTransaction);
                    }
                }
            },
            cancellationToken);
    }

    /// <summary>
    /// Readies <paramref name="contexts"/> for a retry of the operation: clears their change trackers, or throws when
    /// they held unsaved changes before the call, because clearing would drop them and the operation cannot repeat
    /// them.
    /// </summary>
    /// <param name="contexts">The contexts the operation runs on.</param>
    /// <param name="hadUnsavedChanges">Whether a change tracker held unsaved changes before the first attempt.</param>
    /// <exception cref="InvalidOperationException"><paramref name="hadUnsavedChanges"/> is <see langword="true"/>.</exception>
    public static void Prepare(IEnumerable<DbContext> contexts, bool hadUnsavedChanges)
    {
        if (hadUnsavedChanges)
        {
            throw new InvalidOperationException(
                "A transient fault interrupted ExecuteInTransactionAsync, and the operation cannot be retried: the change tracker held unsaved changes before the call, and a retry runs the operation from a clean change tracker. Make the changes inside the operation, so that a retry can repeat them.");
        }

        ClearChangeTrackers(contexts);
    }

    private static void ClearChangeTrackers(IEnumerable<DbContext> contexts)
    {
        foreach (var context in contexts)
        {
            context.ChangeTracker.Clear();
        }
    }
}
