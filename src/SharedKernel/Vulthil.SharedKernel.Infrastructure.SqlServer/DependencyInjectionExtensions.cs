using Aspire.Microsoft.EntityFrameworkCore.SqlServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Vulthil.SharedKernel.Infrastructure.Relational;
using Vulthil.SharedKernel.Infrastructure.SqlServer.OutboxProcessing;

namespace Vulthil.SharedKernel.Infrastructure.SqlServer;

/// <summary>
/// Extensions to configure provider-specific behavior for database infrastructure when using SQL Server or Azure SQL.
/// </summary>
public static class DependencyInjectionExtensions
{
    /// <summary>
    /// Configures the database infrastructure to use the SQL Server-optimized outbox strategy and
    /// registers an Aspire-wired <see cref="DbContext"/> for the connection string key.
    /// </summary>
    /// <remarks>
    /// The actual call to <c>AddSqlServerDbContext</c> is deferred until the full configurator chain
    /// has executed, so the order of <see cref="UseSqlServer{TContext}"/>,
    /// <see cref="IDatabaseInfrastructureConfigurator{TDbContext}.EnableOutboxProcessing"/>, and
    /// <see cref="IDatabaseInfrastructureConfigurator{TDbContext}.UseOutboxStore{TStore}"/> is irrelevant: the
    /// SQL Server-optimized outbox store is applied as a default, so a custom store selected via
    /// <c>UseOutboxStore</c> is preserved no matter where in the chain this method is called.
    /// The outbox processor runs its transactional unit inside the context's execution strategy
    /// (<c>Database.CreateExecutionStrategy().ExecuteAsync</c>), so the retrying execution strategy that the Aspire
    /// integration turns on is fully supported and there is no need to force <c>DisableRetry</c>. All settings —
    /// including <c>CommandTimeout</c> — are left to the caller.
    /// The context options also get a model convention that writes the filter of the pending-message index from the
    /// final column mapping, so the outbox columns of a context mapped with
    /// <see cref="SqlServerOutboxModelBuilderExtensions.ApplySqlServerOutbox"/> can be renamed before or after that call
    /// (see its remarks).
    /// </remarks>
    /// <typeparam name="TDbContext">The application's <c>DbContext</c>; with outbox processing, it implements <c>ISaveOutboxMessages</c>.</typeparam>
    /// <param name="configurator">The database infrastructure configurator.</param>
    /// <param name="connectionStringKey">The key for the connection string.</param>
    /// <param name="configureSettings">Optional action to configure SQL Server-specific settings.</param>
    /// <param name="configureDbContextOptions">Optional action to configure the <see cref="DbContextOptionsBuilder"/>.</param>
    /// <returns>The configurator for chaining.</returns>
    public static IDatabaseInfrastructureConfigurator<TDbContext> UseSqlServer<TDbContext>(
        this IDatabaseInfrastructureConfigurator<TDbContext> configurator,
        string connectionStringKey,
        Action<MicrosoftEntityFrameworkCoreSqlServerSettings>? configureSettings = null,
        Action<DbContextOptionsBuilder>? configureDbContextOptions = null)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(configurator);

        configurator.UseDefaultOutboxStore<SqlServerOutboxStore<TDbContext>>();

        configurator.OnConfigured(c =>
        {
            c.HostApplicationBuilder.AddSqlServerDbContext<TDbContext>(connectionStringKey, configureSettings, options =>
            {
                configureDbContextOptions?.Invoke(options);

                // Added after the caller's options so the filter convention runs after any model-finalizing
                // convention the caller adds, and sees the column names that convention leaves.
                SqlServerOutboxOptionsExtension.AddTo(options);
            });

            if (c.OutboxProcessingEnabled)
            {
                c.HostApplicationBuilder.Services.AddRelationalOutboxCommitTrigger();
            }
        });

        return configurator;
    }
}
