using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.SharedKernel.Application.Data;
using Vulthil.SharedKernel.Infrastructure.Data;
using Vulthil.SharedKernel.Infrastructure.Relational.OutboxProcessing;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Vulthil.SharedKernel.Outbox.Testing;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Infrastructure.Relational.Tests;

/// <summary>
/// Pins the optional <see cref="BaseDbContext"/>: a context derived from it is its own <see cref="IUnitOfWork"/>, in the
/// host and in the outbox relay, and applies the entity type configurations that its configuration assembly and type
/// constraints select. The other tests use plain <see cref="DbContext"/> types.
/// </summary>
public sealed class BaseDbContextTests : BaseUnitTestCase
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    protected override async ValueTask InitializeAsyncCore()
    {
        await _connection.OpenAsync(CancellationToken);
        await using var context = NewContext();
        await context.Database.EnsureCreatedAsync(CancellationToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _connection.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task AddDbContextMakesTheDerivedContextTheUnitOfWorkOfTheHost()
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddDbContext<OrdersDbContext>(database => database.OnConfigured(configurator =>
            configurator.HostApplicationBuilder.Services.AddDbContext<OrdersDbContext>(options => options.UseSqlite(_connection))));
        await using var services = builder.Services.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();

        // Act
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        // Assert
        unitOfWork.ShouldBeSameAs(scope.ServiceProvider.GetRequiredService<OrdersDbContext>());
    }

    [Fact]
    public async Task ExecuteInTransactionAsyncRunsTheOperationInATransactionAndCommitsIt()
    {
        // Arrange
        await using var context = NewContext();
        var inTransaction = false;

        // Act
        await context.ExecuteInTransactionAsync(cancellationToken =>
        {
            inTransaction = context.IsInTransaction;
            context.Orders.Add(new Order { Name = "committed" });
            return context.SaveChangesAsync(cancellationToken);
        }, CancellationToken);

        // Assert
        inTransaction.ShouldBeTrue();
        context.IsInTransaction.ShouldBeFalse();
        await using var verify = NewContext();
        (await verify.Orders.Select(order => order.Name).ToArrayAsync(CancellationToken)).ShouldBe(["committed"]);
    }

    [Fact]
    public async Task ARelayUnitRunsInATransactionThatTheContextOpensAsItsOwnUnitOfWork()
    {
        // Arrange
        await using var seed = NewContext();
        seed.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(),
            Type = "Test",
            Content = "{}",
            OccurredOnUtc = DateTimeOffset.UtcNow,
            Destination = OutboxDestination.DomainEvent,
        });
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = new RelationalOutboxStore<OrdersDbContext>(context, TimeProvider.System);
        var inTransaction = false;

        // Act
        var processed = await store.RelayBatchAsync((_, _) =>
        {
            inTransaction = context.IsInTransaction;
            return Task.FromResult<string?>(null);
        }, CancellationToken);

        // Assert
        processed.ShouldBe(1);
        inTransaction.ShouldBeTrue();
        await using var verify = NewContext();
        (await verify.OutboxMessages.SingleAsync(CancellationToken)).ProcessedOnUtc.ShouldNotBeNull();
    }

    [Fact]
    public void TheModelAppliesTheConfigurationThatTheConfigurationAssemblyAndTypeConstraintsSelect()
    {
        // Arrange
        using var context = NewContext();

        // Act
        var tableName = context.Model.FindEntityType(typeof(Order))?.GetTableName();

        // Assert
        tableName.ShouldBe(OrderConfiguration.TableName);
    }

    private OrdersDbContext NewContext() => new(new DbContextOptionsBuilder<OrdersDbContext>().UseSqlite(_connection).Options);

    public sealed class Order
    {
        public Guid Id { get; init; } = Guid.NewGuid();

        public required string Name { get; set; }
    }

    public sealed class OrderConfiguration : IEntityTypeConfiguration<Order>
    {
        public const string TableName = "orders";

        public void Configure(EntityTypeBuilder<Order> builder) => builder.ToTable(TableName);
    }

    public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : BaseDbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override Assembly? ConfigurationAssembly => typeof(OrdersDbContext).Assembly;

        protected override Func<Type, bool>? ConfigurationTypeConstraints => type => type == typeof(OrderConfiguration);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyOutbox();
            ConfigureOutboxDateConversions(modelBuilder);
        }

        /// <summary>
        /// SQLite cannot order or compare <see cref="DateTimeOffset"/> columns, so the outbox timestamps are stored as
        /// UTC <see cref="DateTime"/> values for these tests.
        /// </summary>
        private static void ConfigureOutboxDateConversions(ModelBuilder modelBuilder)
        {
            var utcConverter = new ValueConverter<DateTimeOffset, DateTime>(
                value => value.UtcDateTime,
                value => new DateTimeOffset(value, TimeSpan.Zero));

            var entity = modelBuilder.Entity<OutboxMessage>();
            entity.Property(message => message.OccurredOnUtc).HasConversion(utcConverter);
            entity.Property(message => message.ProcessedOnUtc).HasConversion(utcConverter);
            entity.Property(message => message.FailedOnUtc).HasConversion(utcConverter);
        }
    }
}
