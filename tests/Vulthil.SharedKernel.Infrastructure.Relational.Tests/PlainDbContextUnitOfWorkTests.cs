using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.SharedKernel.Application.Data;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Infrastructure.Relational.Tests;

/// <summary>
/// Pins what <c>ExecuteInTransactionAsync</c> on the <see cref="IUnitOfWork"/> that <c>AddDbContext</c> gives one plain
/// <see cref="DbContext"/> does with the change tracker, on SQLite under a strategy that retries once on a
/// <see cref="TimeoutException"/>: the first attempt keeps what the context tracked before the call, a retry starts
/// from a clean change tracker, and a retry that would drop unsaved changes from before the call throws instead. A
/// rollback leaves a clean change tracker too, unless the transaction belongs to an outer owner.
/// </summary>
public sealed class PlainDbContextUnitOfWorkTests : BaseUnitTestCase
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Lazy<IHost> _lazyHost;
    private AsyncServiceScope? _scope;
    private bool _withRetries = true;

    public PlainDbContextUnitOfWorkTests()
    {
        _lazyHost = new(BuildHost);
    }

    private IServiceProvider Services => (_scope ??= _lazyHost.Value.Services.CreateAsyncScope()).ServiceProvider;

    private IUnitOfWork Target => Services.GetRequiredService<IUnitOfWork>();

    private OrdersDbContext Context => Services.GetRequiredService<OrdersDbContext>();

    protected override async ValueTask InitializeAsyncCore()
    {
        await _connection.OpenAsync(CancellationToken);
        await using var context = NewContext();
        await context.Database.EnsureCreatedAsync(CancellationToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_scope is { } scope)
        {
            await scope.DisposeAsync();
        }

        if (_lazyHost.IsValueCreated)
        {
            _lazyHost.Value.Dispose();
        }

        await _connection.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task AnOrderAddedBeforeTheCallIsSavedInTheTransaction()
    {
        // Arrange
        Context.Orders.Add(new Order { Name = "added before" });

        // Act
        await Target.ExecuteInTransactionAsync(cancellationToken => Context.SaveChangesAsync(cancellationToken), CancellationToken);

        // Assert
        (await OrderNamesAsync()).ShouldBe(["added before"]);
    }

    [Fact]
    public async Task AnOrderLoadedBeforeTheCallAndRenamedInsideIsSaved()
    {
        // Arrange
        await SeedOrderAsync("draft");
        var order = await Context.Orders.SingleAsync(CancellationToken);

        // Act
        await Target.ExecuteInTransactionAsync(cancellationToken =>
        {
            order.Name = "shipped";
            return Context.SaveChangesAsync(cancellationToken);
        }, CancellationToken);

        // Assert
        (await OrderNamesAsync()).ShouldBe(["shipped"]);
    }

    [Fact]
    public async Task ARetryRunsTheOperationAgainFromACleanChangeTracker()
    {
        // Arrange
        var attempts = 0;

        // Act
        await Target.ExecuteInTransactionAsync(cancellationToken =>
        {
            attempts++;
            Context.Orders.Add(new Order { Name = $"attempt {attempts}" });
            if (attempts == 1)
            {
                throw new TimeoutException("transient");
            }

            return Context.SaveChangesAsync(cancellationToken);
        }, CancellationToken);

        // Assert
        attempts.ShouldBe(2);
        (await OrderNamesAsync()).ShouldBe(["attempt 2"]);
    }

    [Fact]
    public async Task ARetryThrowsInsteadOfDroppingUnsavedChangesFromBeforeTheCall()
    {
        // Arrange
        Context.Orders.Add(new Order { Name = "added before" });
        var attempts = 0;

        // Act
        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Target.ExecuteInTransactionAsync(cancellationToken =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new TimeoutException("transient");
            }

            return Context.SaveChangesAsync(cancellationToken);
        }, CancellationToken));

        // Assert
        attempts.ShouldBe(1);
        exception.Message.ShouldContain("held unsaved changes before the call");
        (await OrderNamesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOrderOnlyReadBeforeTheCallDoesNotBlockARetry()
    {
        // Arrange
        await SeedOrderAsync("existing");
        _ = await Context.Orders.SingleAsync(CancellationToken);
        var attempts = 0;

        // Act
        await Target.ExecuteInTransactionAsync(cancellationToken =>
        {
            attempts++;
            Context.Orders.Add(new Order { Name = "new" });
            if (attempts == 1)
            {
                throw new TimeoutException("transient");
            }

            return Context.SaveChangesAsync(cancellationToken);
        }, CancellationToken);

        // Assert
        attempts.ShouldBe(2);
        (await OrderNamesAsync()).ShouldBe(["existing", "new"], ignoreOrder: true);
    }

    [Fact]
    public async Task InsideAnOpenTransactionTheOperationJoinsItAndTheOuterTransactionDecides()
    {
        // Arrange
        _withRetries = false;
        await using var outer = await Context.Database.BeginTransactionAsync(CancellationToken);
        Context.Orders.Add(new Order { Name = "joined" });

        // Act
        await Target.ExecuteInTransactionAsync(cancellationToken => Context.SaveChangesAsync(cancellationToken), CancellationToken);
        var namesInsideTheOuterTransaction = await Context.Orders.AsNoTracking().Select(order => order.Name).ToArrayAsync(CancellationToken);
        await outer.RollbackAsync(CancellationToken);

        // Assert
        namesInsideTheOuterTransaction.ShouldBe(["joined"]);
        (await OrderNamesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOrderAddedByAFailedOperationIsNotSavedByTheNextSave()
    {
        // Arrange
        await Target.ExecuteInTransactionAsync(_ =>
        {
            Context.Orders.Add(new Order { Name = "failed" });
            return Task.FromResult(false);
        }, static succeeded => succeeded, CancellationToken);
        Context.Orders.Add(new Order { Name = "next" });

        // Act
        await Context.SaveChangesAsync(CancellationToken);

        // Assert
        (await OrderNamesAsync()).ShouldBe(["next"]);
    }

    [Fact]
    public async Task AnOrderSavedByAFailedOperationIsNotUpdatedByTheNextSave()
    {
        // Arrange
        var order = new Order { Name = "failed" };
        await Target.ExecuteInTransactionAsync(async cancellationToken =>
        {
            Context.Orders.Add(order);
            await Context.SaveChangesAsync(cancellationToken);
            return false;
        }, static succeeded => succeeded, CancellationToken);
        order.Name = "renamed";

        // Act
        var written = await Context.SaveChangesAsync(CancellationToken);

        // Assert
        written.ShouldBe(0);
        (await OrderNamesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOrderAddedByAnOperationThatThrowsIsNotSavedByTheNextSave()
    {
        // Arrange
        await Should.ThrowAsync<InvalidOperationException>(() => Target.ExecuteInTransactionAsync<bool>(_ =>
        {
            Context.Orders.Add(new Order { Name = "failed" });
            throw new InvalidOperationException("permanent");
        }, CancellationToken));
        Context.Orders.Add(new Order { Name = "next" });

        // Act
        await Context.SaveChangesAsync(CancellationToken);

        // Assert
        (await OrderNamesAsync()).ShouldBe(["next"]);
    }

    [Fact]
    public async Task AnOrderAddedBeforeTheCallIsForgottenWithTheFailedOperation()
    {
        // Arrange
        Context.Orders.Add(new Order { Name = "added before" });
        await Target.ExecuteInTransactionAsync(static _ => Task.FromResult(false), static succeeded => succeeded, CancellationToken);

        // Act
        var written = await Context.SaveChangesAsync(CancellationToken);

        // Assert
        written.ShouldBe(0);
        (await OrderNamesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOrderLoadedBeforeAFailedOperationMustBeLoadedAgainToBeChanged()
    {
        // Arrange
        await SeedOrderAsync("draft");
        var loadedBefore = await Context.Orders.SingleAsync(CancellationToken);
        await Target.ExecuteInTransactionAsync(static _ => Task.FromResult(false), static succeeded => succeeded, CancellationToken);
        var loadedAfter = await Context.Orders.SingleAsync(CancellationToken);
        loadedAfter.Name = "shipped";

        // Act
        await Context.SaveChangesAsync(CancellationToken);

        // Assert
        Context.Entry(loadedBefore).State.ShouldBe(EntityState.Detached);
        (await OrderNamesAsync()).ShouldBe(["shipped"]);
    }

    [Fact]
    public async Task InsideAnOpenTransactionAFailedOperationLeavesItsChangesToTheOuterTransaction()
    {
        // Arrange
        _withRetries = false;
        await using var outer = await Context.Database.BeginTransactionAsync(CancellationToken);
        Context.Orders.Add(new Order { Name = "outer" });
        await Target.ExecuteInTransactionAsync(_ =>
        {
            Context.Orders.Add(new Order { Name = "joined" });
            return Task.FromResult(false);
        }, static succeeded => succeeded, CancellationToken);

        // Act
        await Context.SaveChangesAsync(CancellationToken);
        await outer.CommitAsync(CancellationToken);

        // Assert
        (await OrderNamesAsync()).ShouldBe(["outer", "joined"], ignoreOrder: true);
    }

    [Fact]
    public async Task InsideAnOpenTransactionAnOperationThatThrowsLeavesItsChangesToTheOuterTransaction()
    {
        // Arrange
        _withRetries = false;
        await using var outer = await Context.Database.BeginTransactionAsync(CancellationToken);
        Context.Orders.Add(new Order { Name = "outer" });
        await Should.ThrowAsync<InvalidOperationException>(() => Target.ExecuteInTransactionAsync<bool>(
            static _ => throw new InvalidOperationException("permanent"), CancellationToken));

        // Act
        await Context.SaveChangesAsync(CancellationToken);
        await outer.CommitAsync(CancellationToken);

        // Assert
        (await OrderNamesAsync()).ShouldBe(["outer"]);
    }

    private IHost BuildHost()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddDbContext<OrdersDbContext>(database => database.OnConfigured(configurator =>
            configurator.HostApplicationBuilder.Services.AddDbContext<OrdersDbContext>(options => options.UseSqlite(_connection, sqlite =>
            {
                if (_withRetries)
                {
                    sqlite.ExecutionStrategy(dependencies => new RetryOnceExecutionStrategy(dependencies));
                }
            }))));
        return builder.Build();
    }

    private OrdersDbContext NewContext() => new(new DbContextOptionsBuilder<OrdersDbContext>().UseSqlite(_connection).Options);

    private async Task SeedOrderAsync(string name)
    {
        await using var context = NewContext();
        context.Orders.Add(new Order { Name = name });
        await context.SaveChangesAsync(CancellationToken);
    }

    private async Task<string[]> OrderNamesAsync()
    {
        await using var context = NewContext();
        return await context.Orders.Select(order => order.Name).ToArrayAsync(CancellationToken);
    }

    public sealed class Order
    {
        public Guid Id { get; init; } = Guid.NewGuid();

        public required string Name { get; set; }
    }

    public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();
    }

    /// <summary>
    /// Retries once, with no delay, when the operation throws a <see cref="TimeoutException"/>, standing in for a
    /// provider's retrying strategy and its transient faults.
    /// </summary>
    public sealed class RetryOnceExecutionStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;
    }
}
