using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Vulthil.SharedKernel.Application.Data;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

namespace Vulthil.SharedKernel.Infrastructure.Data;

/// <summary>
/// Optional base <see cref="DbContext"/> that implements <see cref="IUnitOfWork"/> and <see cref="ISaveOutboxMessages"/>
/// for outbox integration, and applies the entity type configurations of one assembly.
/// </summary>
/// <remarks>
/// A context does not need this base class: <c>AddDbContext</c> accepts any <see cref="DbContext"/>, gives the host an
/// <see cref="IUnitOfWork"/> with the same behavior, and needs only <see cref="ISaveOutboxMessages"/> on a context with
/// outbox processing.
/// </remarks>
/// <param name="options">The options for configuring the context.</param>
public abstract class BaseDbContext(DbContextOptions options) : DbContext(options), IUnitOfWork, ISaveOutboxMessages
{
    private DbContextUnitOfWork UnitOfWork => field ??= new DbContextUnitOfWork(this);

    /// <inheritdoc />
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    /// <summary>
    /// Gets a value indicating whether the context currently has an active database transaction.
    /// </summary>
    public bool IsInTransaction => Database.CurrentTransaction is not null;

    /// <summary>
    /// Gets the assembly containing EF Core entity type configurations to apply during model creation.
    /// Return <see langword="null"/> to skip automatic configuration scanning.
    /// </summary>
    protected abstract Assembly? ConfigurationAssembly { get; }
    /// <summary>
    /// Gets an optional type filter predicate applied when scanning for entity type configurations.
    /// When <see langword="null"/>, all configurations in <see cref="ConfigurationAssembly"/> are applied.
    /// </summary>
    protected virtual Func<Type, bool>? ConfigurationTypeConstraints { get; }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        if (ConfigurationAssembly is not null)
        {
            modelBuilder.ApplyConfigurationsFromAssembly(ConfigurationAssembly, ConfigurationTypeConstraints);
        }
    }

    /// <inheritdoc />
    public Task<IUnitOfWorkTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        UnitOfWork.BeginTransactionAsync(cancellationToken);

    /// <inheritdoc />
    public Task<TResult> ExecuteInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken) =>
        UnitOfWork.ExecuteInTransactionAsync(operation, cancellationToken);

    /// <inheritdoc />
    public Task<TResult> ExecuteInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>> operation, Func<TResult, bool> shouldCommit, CancellationToken cancellationToken = default) =>
        UnitOfWork.ExecuteInTransactionAsync(operation, shouldCommit, cancellationToken);
}
