using Microsoft.EntityFrameworkCore;
using Vulthil.SharedKernel.Application.Data;

namespace Vulthil.SharedKernel.Infrastructure.Data;

/// <summary>
/// The unit of work of one context: saves and transactions run on that context. It is the host's
/// <see cref="IUnitOfWork"/> when the host registers one context that does not implement <see cref="IUnitOfWork"/>, and
/// <see cref="BaseDbContext"/> implements <see cref="IUnitOfWork"/> with it.
/// </summary>
/// <param name="context">The registered context.</param>
internal sealed class DbContextUnitOfWork(DbContext context) : IUnitOfWork
{
    /// <inheritdoc />
    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => context.SaveChangesAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IUnitOfWorkTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        new DbContextTransactionWrapper(await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public Task<TResult> ExecuteInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken) =>
        ExecuteInTransactionAsync(operation, static _ => true, cancellationToken);

    /// <inheritdoc />
    public async Task<TResult> ExecuteInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>> operation, Func<TResult, bool> shouldCommit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(shouldCommit);

        if (context.Database.CurrentTransaction is not null)
        {
            // Already inside a transaction (e.g. an outer filter opened it) — join it; the outer owns the commit.
            return await operation(cancellationToken).ConfigureAwait(false);
        }

        var hadUnsavedChanges = context.ChangeTracker.HasChanges();
        return await UnitOfWorkRetry.ExecuteAsync(
            [context],
            context.Database.CreateExecutionStrategy(),
            BeginTransactionAsync,
            () => UnitOfWorkRetry.Prepare([context], hadUnsavedChanges),
            operation,
            shouldCommit,
            cancellationToken).ConfigureAwait(false);
    }
}
