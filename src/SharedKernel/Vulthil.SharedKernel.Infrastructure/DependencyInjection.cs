using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Vulthil.SharedKernel.Application.Data;
using Vulthil.SharedKernel.Infrastructure.Data;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

namespace Vulthil.SharedKernel.Infrastructure;

/// <summary>
/// Provides extension methods for registering infrastructure-layer services.
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// Registers a context with unit-of-work and optional outbox processing. The context needs no base class.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The context becomes the host's <see cref="IUnitOfWork"/>: when it implements <see cref="IUnitOfWork"/>, that
    /// implementation is used, and otherwise the host gets a unit of work that runs on the context. A context with
    /// outbox processing must implement <see cref="ISaveOutboxMessages"/>. When the host registers several contexts with this
    /// method, <see cref="IUnitOfWork"/> spans all of them: saves and transactions cover every context, and the contexts
    /// commit one by one, in registration order with the outbox-enabled context last. So a failed commit can leave a
    /// saved change without its message, but never a message for a change that was not saved.
    /// </para>
    /// <para>
    /// A commit is atomic per context only. When a commit fails after another context committed, the committed changes
    /// stay saved, the rest is rolled back, and <see cref="IUnitOfWork.ExecuteInTransactionAsync{TResult}(Func{CancellationToken, Task{TResult}}, Func{TResult, bool}, CancellationToken)"/>
    /// throws <see cref="InvalidOperationException"/> instead of retrying. Retries follow the execution strategy of the
    /// first registered context. A context whose provider has no transactions (for example Cosmos DB) stays out of the
    /// transaction. To make one context the unit of work instead, register <see cref="IUnitOfWork"/> yourself after
    /// the <c>AddDbContext</c> calls.
    /// </para>
    /// </remarks>
    /// <typeparam name="TDbContext">The concrete DbContext type.</typeparam>
    /// <param name="hostApplicationBuilder">The host application builder.</param>
    /// <param name="databaseInfrastructureConfiguratorAction">An action to configure the database infrastructure.</param>
    /// <returns>The host application builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// Outbox processing is enabled, and <typeparamref name="TDbContext"/> does not implement <see cref="ISaveOutboxMessages"/>.
    /// </exception>
    public static IHostApplicationBuilder AddDbContext<TDbContext>(this IHostApplicationBuilder hostApplicationBuilder, Action<IDatabaseInfrastructureConfigurator<TDbContext>> databaseInfrastructureConfiguratorAction)
        where TDbContext : DbContext
    {
        var databaseInfrastructureConfigurator = new DatabaseInfrastructureConfigurator<TDbContext>(hostApplicationBuilder);
        databaseInfrastructureConfiguratorAction(databaseInfrastructureConfigurator);

        if (databaseInfrastructureConfigurator.OutboxProcessingEnabled && !typeof(ISaveOutboxMessages).IsAssignableFrom(typeof(TDbContext)))
        {
            throw new InvalidOperationException(
                $"Outbox processing is enabled for '{typeof(TDbContext).Name}', but it does not implement ISaveOutboxMessages. " +
                "Implement ISaveOutboxMessages on the context, so that its domain events are saved to the outbox.");
        }

        databaseInfrastructureConfigurator.FinalizeConfiguration();

        UnitOfWorkRegistry.Register(
            hostApplicationBuilder.Services,
            typeof(TDbContext),
            databaseInfrastructureConfigurator.DbContextLifetime,
            databaseInfrastructureConfigurator.OutboxProcessingEnabled);

        if (databaseInfrastructureConfigurator.OutboxProcessingEnabled)
        {
            hostApplicationBuilder.Services.AddOutboxProcessing(databaseInfrastructureConfigurator);
        }

        return hostApplicationBuilder;
    }

    /// <summary>
    /// Registers a context with an additional service interface, unit-of-work, and optional outbox processing.
    /// </summary>
    /// <typeparam name="TDbContextInterface">The service interface to register the context as.</typeparam>
    /// <typeparam name="TDbContext">The concrete DbContext type.</typeparam>
    /// <param name="hostApplicationBuilder">The host application builder.</param>
    /// <param name="databaseInfrastructureConfiguratorAction">An action to configure the database infrastructure.</param>
    /// <returns>The host application builder for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// Outbox processing is enabled, and <typeparamref name="TDbContext"/> does not implement <see cref="ISaveOutboxMessages"/>.
    /// </exception>
    public static IHostApplicationBuilder AddDbContext<TDbContextInterface, TDbContext>(this IHostApplicationBuilder hostApplicationBuilder, Action<IDatabaseInfrastructureConfigurator<TDbContext>> databaseInfrastructureConfiguratorAction)
        where TDbContext : DbContext, TDbContextInterface
        where TDbContextInterface : class
    {
        hostApplicationBuilder.AddDbContext(databaseInfrastructureConfiguratorAction);

        var dbContextLifetime = FindLifetime(hostApplicationBuilder.Services, typeof(TDbContext));

        hostApplicationBuilder.Services.Add(new ServiceDescriptor(
            typeof(TDbContextInterface),
            sp => sp.GetRequiredService<TDbContext>(),
            dbContextLifetime));

        return hostApplicationBuilder;
    }

    private static void AddOutboxProcessing<TDbContext>(this IServiceCollection services, DatabaseInfrastructureConfigurator<TDbContext> configurator)
        where TDbContext : DbContext
    {
        var dbContextLifetime = configurator.DbContextLifetime;

        services.Add(new ServiceDescriptor(
            typeof(IDbContextOptionsConfiguration<TDbContext>),
            typeof(OutboxInterceptorDbContextOptionsConfiguration<TDbContext>),
            configurator.DbContextOptionsLifetime));

        // The engine (options, signal, processor, background service, in-process domain-event sink) registers its own
        // internals; the EF-specific store, capture interceptor, relay wake-up, and context marker are wired here.
        services.AddOutboxEngine(configurator.OutboxOptionsAction, dbContextLifetime);

        services.TryAddSingleton<OutboxRelayWakeup>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOutboxInterceptor, DomainEventsToOutboxMessageSaveChangesInterceptor>());

        services.Add(new ServiceDescriptor(
            typeof(ISaveOutboxMessages),
            sp => sp.GetRequiredService<TDbContext>(),
            dbContextLifetime));

        var storeType = configurator.OutboxStoreType ?? typeof(EntityFrameworkOutboxStore<TDbContext>);
        services.Add(new ServiceDescriptor(typeof(IOutboxStore), storeType, dbContextLifetime));
    }

    /// <summary>
    /// Returns the <see cref="ServiceLifetime"/> of the last non-keyed descriptor in <paramref name="services"/>
    /// whose <see cref="ServiceDescriptor.ServiceType"/> equals <paramref name="serviceType"/>, or
    /// <see cref="ServiceLifetime.Scoped"/> if no such descriptor exists. Walking in reverse mirrors
    /// the DI container's "last registration wins" rule when resolving a single service, and keyed
    /// descriptors are skipped because an unkeyed resolution never uses them.
    /// </summary>
    internal static ServiceLifetime FindLifetime(IServiceCollection services, Type serviceType)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType == serviceType && !descriptor.IsKeyedService)
            {
                return descriptor.Lifetime;
            }
        }
        return ServiceLifetime.Scoped;
    }

    /// <summary>
    /// Ensures the database for <typeparamref name="TDbContext"/> has been created.
    /// </summary>
    /// <remarks>
    /// Does nothing while a build runs the application to read its OpenAPI document, because the build has no database.
    /// </remarks>
    /// <typeparam name="TDbContext">The DbContext type.</typeparam>
    /// <param name="host">The host whose services to use.</param>
    public static Task EnsureCreatedAsync<TDbContext>(this IHost host)
       where TDbContext : DbContext
       => host.Services.EnsureCreatedAsync<TDbContext>();

    /// <summary>
    /// Ensures the database for <typeparamref name="TDbContext"/> has been created using the provided service provider.
    /// </summary>
    /// <remarks>
    /// Does nothing while a build runs the application to read its OpenAPI document, because the build has no database.
    /// </remarks>
    /// <typeparam name="TDbContext">The DbContext type.</typeparam>
    /// <param name="services">The service provider to resolve the context from.</param>
    public static async Task EnsureCreatedAsync<TDbContext>(this IServiceProvider services)
        where TDbContext : DbContext
    {
        if (OpenApiDocumentBuild.IsRunning)
        {
            return;
        }

        var scope = services.CreateAsyncScope();
        await using var _ = scope.ConfigureAwait(false);
        var context = scope.ServiceProvider.GetRequiredService<TDbContext>();
        await context.Database.EnsureCreatedAsync().ConfigureAwait(false);
    }
}
