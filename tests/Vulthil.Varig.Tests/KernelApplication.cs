using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Varig;
using Varig.Testing;
using Vulthil.SharedKernel.Application;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Vulthil.SharedKernel.Outbox.Testing;

namespace Vulthil.Varig.Tests;

/// <summary>
/// A Vulthil.SharedKernel application on SQLite with the shared outbox and Varig in one container. It has no hosted
/// services: the outbox relays only when a test calls <see cref="RelayAsync"/>, and the workflows run only when it calls
/// <see cref="WorkflowTestHost.RunUntilIdleAsync"/>.
/// </summary>
internal sealed class KernelApplication : IAsyncDisposable
{
    private readonly SqliteConnection _connection;

    private KernelApplication(SqliteConnection connection, WorkflowTestHost workflows)
    {
        _connection = connection;
        Workflows = workflows;
    }

    public WorkflowTestHost Workflows { get; }

    public static Task<KernelApplication> StartAsync(Action<SharedKernelBuilder>? configure, CancellationToken cancellationToken) =>
        StartAsync(configure, static _ => { }, cancellationToken);

    public static async Task<KernelApplication> StartAsync(
        Action<SharedKernelBuilder>? configure,
        Action<VarigBuilder> configureVarig,
        CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(cancellationToken);
        var workflows = WorkflowTestHost.Create(
            varig => configureVarig(varig
                .AddWorkflow<OrderWorkflow>()
                .AddWorkflow<InvoiceWorkflow>()
                .AddWorkflow<TwoPaymentsWorkflow>()
                .AddEvent<PaymentReceived>(payment => payment.OrderId)
                .UseSharedKernel(configure)),
            services => services
                .AddLogging()
                .AddHandlers(handlers => handlers.RegisterHandlerAssemblies(typeof(KernelApplication).Assembly))
                .AddOutboxEngine()
                .RemoveAll<IHostedService>()
                .AddDbContext<OrdersDbContext>(options => options.UseSqlite(connection))
                .AddScoped<IOutboxStore, EntityFrameworkOutboxStore<OrdersDbContext>>());
        await using (var scope = workflows.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().Database.EnsureCreatedAsync(cancellationToken);
        }

        return new KernelApplication(connection, workflows);
    }

    public Task<WorkflowRun?> FindRunAsync(string workflowId, CancellationToken cancellationToken) =>
        Workflows.Client.GetRunAsync(workflowId, cancellationToken);

    /// <summary>Relays one batch of the outbox the way the outbox relay does, through the registered dispatchers.</summary>
    /// <returns>The number of rows relayed.</returns>
    public async Task<int> RelayAsync(CancellationToken cancellationToken)
    {
        await using var scope = Workflows.Services.CreateAsyncScope();
        var dispatchers = scope.ServiceProvider.GetServices<IOutboxDispatcher>().ToList();
        return await scope.ServiceProvider.GetRequiredService<IOutboxStore>().RelayBatchAsync(
            async (message, token) =>
            {
                await dispatchers.First(dispatcher => dispatcher.Handles(message.Destination)).DispatchAsync(message, token);
                return null;
            },
            cancellationToken);
    }

    /// <summary>
    /// Marks every relayed outbox row as not relayed, as a relay that stops between the dispatch and the mark leaves it,
    /// so the next <see cref="RelayAsync"/> dispatches the rows again.
    /// </summary>
    public async Task ResetRelayedRowsAsync(CancellationToken cancellationToken)
    {
        await using var scope = Workflows.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().OutboxMessages.ExecuteUpdateAsync(
            setters => setters.SetProperty(message => message.ProcessedOnUtc, (DateTimeOffset?)null),
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await Workflows.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
