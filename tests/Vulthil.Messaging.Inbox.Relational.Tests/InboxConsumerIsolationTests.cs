using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.Inbox.EntityFrameworkCore;
using Vulthil.Messaging.TestHarness;
using Vulthil.xUnit;

namespace Vulthil.Messaging.Inbox.Relational.Tests;

/// <summary>
/// Runs consumers through the whole consume pipeline with the relational inbox: every consumer processes every message
/// once, whatever other consumers and message types use the same idempotency key.
/// </summary>
public sealed class InboxConsumerIsolationTests : BaseUnitTestCase
{
    private const string OrderKey = "order-42";
    private const string MessageId = "message-1";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ConsumerLog _log = new();
    private readonly List<IHost> _hosts = [];

    protected override async ValueTask InitializeAsyncCore() => await _connection.OpenAsync(CancellationToken);

    protected override async ValueTask DisposeAsyncCore()
    {
        _hosts.ForEach(static host => host.Dispose());
        await _connection.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task EveryConsumerOnOneQueueProcessesTheMessageOnce()
    {
        // Arrange
        var host = await CreateHostAsync(messaging =>
        {
            messaging.ConfigureQueue("orders", queue =>
            {
                queue.AddConsumer<EmailConsumer>();
                queue.AddConsumer<InvoiceConsumer>();
            });
            messaging.AddIdempotentInbox<OrderPlaced>();
        });

        // Act
        await PublishAsync(host, new OrderPlaced(OrderKey));
        await PublishAsync(host, new OrderPlaced(OrderKey));

        // Assert
        _log.Entries.ShouldBe(["email", "invoice"]);
    }

    [Fact]
    public async Task ConsumersOnTwoQueuesEachProcessTheMessageOnce()
    {
        // Arrange
        var host = await CreateHostAsync(messaging =>
        {
            messaging.ConfigureQueue("emails", queue => queue.AddConsumer<EmailConsumer>());
            messaging.ConfigureQueue("invoices", queue => queue.AddConsumer<InvoiceConsumer>());
            messaging.AddIdempotentInbox<OrderPlaced>();
        });

        // Act
        await PublishAsync(host, new OrderPlaced(OrderKey));
        await PublishAsync(host, new OrderPlaced(OrderKey));

        // Assert
        _log.Entries.ShouldBe(["email", "invoice"], ignoreOrder: true);
    }

    [Fact]
    public async Task TwoMessageTypesWithTheSameBusinessKeyAreBothProcessedOnce()
    {
        // Arrange
        var host = await CreateHostAsync(messaging =>
        {
            messaging.ConfigureQueue("orders", queue =>
            {
                queue.AddConsumer<EmailConsumer>();
                queue.AddConsumer<ShippedConsumer>();
            });
            messaging.AddIdempotentInbox<OrderPlaced>(context => context.Message.OrderId);
            messaging.AddIdempotentInbox<OrderShipped>(context => context.Message.OrderId);
        });

        // Act
        await PublishAsync(host, new OrderPlaced(OrderKey));
        await PublishAsync(host, new OrderShipped(OrderKey));
        await PublishAsync(host, new OrderPlaced(OrderKey));
        await PublishAsync(host, new OrderShipped(OrderKey));

        // Assert
        _log.Entries.ShouldBe(["email", "shipped"]);
    }

    [Fact]
    public async Task OneConsumerOfABaseTypeProcessesEveryMessageTypeWithTheSameBusinessKeyOnce()
    {
        // Arrange
        var host = await CreateHostAsync(messaging =>
        {
            messaging.ConfigureQueue("orders", queue =>
            {
                queue.Subscribe<OrderPlaced>();
                queue.Subscribe<OrderShipped>();
                queue.AddConsumer<AuditConsumer>();
            });
            messaging.AddIdempotentInbox<IOrderEvent>(context => context.Message.OrderId);
        });

        // Act
        await PublishAsync(host, new OrderPlaced(OrderKey));
        await PublishAsync(host, new OrderShipped(OrderKey));
        await PublishAsync(host, new OrderPlaced(OrderKey));

        // Assert
        _log.Entries.ShouldBe(["audit:OrderPlaced", "audit:OrderShipped"]);
    }

    [Fact]
    public async Task ARetryOfAFailedConsumerRunsItAgainAndKeepsTheOtherConsumerSkipped()
    {
        // Arrange
        var host = await CreateHostAsync(messaging =>
        {
            messaging.ConfigureQueue("orders", queue =>
            {
                queue.AddConsumer<FlakyConsumer>(consumer => consumer.UseRetry(retry => retry.Immediate(1)));
                queue.AddConsumer<EmailConsumer>();
            });
            messaging.AddIdempotentInbox<OrderPlaced>();
        });

        // Act
        await PublishAsync(host, new OrderPlaced(OrderKey));
        await PublishAsync(host, new OrderPlaced(OrderKey));

        // Assert
        _log.Entries.ShouldBe(["flaky:0", "email", "flaky:1"]);
    }

    [Theory]
    [InlineData(true, new string[0])]
    [InlineData(false, new[] { "email", "invoice" })]
    public async Task ASharedMarkerBlocksEveryConsumerOnlyWhileSharedMarkersAreHonored(bool honorSharedMarkers, string[] expected)
    {
        // Arrange
        var host = await CreateHostAsync(
            messaging =>
            {
                messaging.ConfigureQueue("orders", queue =>
                {
                    queue.AddConsumer<EmailConsumer>();
                    queue.AddConsumer<InvoiceConsumer>();
                });
                messaging.AddIdempotentInbox<OrderPlaced>();
            },
            options => options.HonorSharedMarkers = honorSharedMarkers);
        await RecordSharedMarkerAsync(host);

        // Act
        await PublishAsync(host, new OrderPlaced(OrderKey));

        // Assert
        _log.Entries.ShouldBe(expected);
    }

    private async Task<IHost> CreateHostAsync(Action<IMessagingConfigurator> configure, Action<InboxOptions>? configureInbox = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging();
        builder.Services.AddSingleton(_log);
        builder.Services.AddDbContext<TestDbContext>(options => options.UseSqlite(_connection));
        builder.Services.AddRelationalInbox<TestDbContext>(configureInbox);
        builder.AddMessaging(messaging =>
        {
            configure(messaging);
            messaging.UseTestHarness();
        });

        var host = builder.Build();
        _hosts.Add(host);

        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync(CancellationToken);
        return host;
    }

    private static async Task PublishAsync<TMessage>(IHost host, TMessage message)
        where TMessage : notnull
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPublisher>().PublishAsync(
            message,
            context =>
            {
                context.SetMessageId(MessageId);
                return ValueTask.CompletedTask;
            },
            CancellationToken);
    }

    private static async Task RecordSharedMarkerAsync(IHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        dbContext.InboxMessages.Add(new InboxMessage { MessageId = MessageId, ProcessedOnUtc = TimeProvider.System.GetUtcNow() });
        await dbContext.SaveChangesAsync(CancellationToken);
    }

    public interface IOrderEvent
    {
        string OrderId { get; }
    }

    public sealed record OrderPlaced(string OrderId) : IOrderEvent;

    public sealed record OrderShipped(string OrderId) : IOrderEvent;

    public sealed class ConsumerLog
    {
        private readonly List<string> _entries = [];

        public IReadOnlyList<string> Entries => _entries;

        public Task AddAsync(string entry)
        {
            _entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    public sealed class EmailConsumer(ConsumerLog log) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default) => log.AddAsync("email");
    }

    public sealed class InvoiceConsumer(ConsumerLog log) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default) => log.AddAsync("invoice");
    }

    public sealed class ShippedConsumer(ConsumerLog log) : IConsumer<OrderShipped>
    {
        public Task ConsumeAsync(IMessageContext<OrderShipped> messageContext, CancellationToken cancellationToken = default) => log.AddAsync("shipped");
    }

    public sealed class AuditConsumer(ConsumerLog log) : IConsumer<IOrderEvent>
    {
        public Task ConsumeAsync(IMessageContext<IOrderEvent> messageContext, CancellationToken cancellationToken = default) =>
            log.AddAsync($"audit:{messageContext.Message.GetType().Name}");
    }

    public sealed class FlakyConsumer(ConsumerLog log) : IConsumer<OrderPlaced>
    {
        public async Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
        {
            await log.AddAsync($"flaky:{messageContext.RetryCount}");
            if (messageContext.RetryCount == 0)
            {
                throw new InvalidOperationException("The first attempt fails.");
            }
        }
    }

    public sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options), ISaveInboxMessages
    {
        public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyRelationalInbox();
    }
}
