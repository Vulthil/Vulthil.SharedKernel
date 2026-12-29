using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.Extensions.Testing;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Data;
using Vulthil.SharedKernel.Outbox;
using Vulthil.TestHost.Data;
using Vulthil.TestHost.Probes;
using Vulthil.xUnit;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Publishes the same header values directly and through the outbox, on the test host with its real database and its
/// real broker: values that the broker client cannot write as they are must reach the consumer on both paths, and must
/// look the same.
/// </summary>
public sealed class TransactionalOutboxHeaderIntegrationTests(
    TransactionalOutboxHeaderIntegrationTests.BrokerWebApplicationFactory factory,
    ITestOutputHelper testOutputHelper)
    : BaseIntegrationTestCase<Program>(factory, testOutputHelper), IClassFixture<TransactionalOutboxHeaderIntegrationTests.BrokerWebApplicationFactory>
{
    private static readonly Dictionary<string, object?> PublishedHeaders = new()
    {
        ["customer"] = new Dictionary<string, object?> { ["name"] = "Acme", ["level"] = 3, ["regions"] = new List<object?> { "eu", null } },
        ["tags"] = new List<object?> { "vip", 5_000_000_000L, 1.5, true, new Dictionary<string, object?> { ["source"] = "web" } },
        ["batch"] = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        ["day"] = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero),
        ["position"] = 5_000_000_000UL,
        ["total"] = 42_949_672.96m,
        ["probe"] = new ProbeCreatedIntegrationEvent(Guid.Empty),
    };

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private IPublisher Publisher => ScopedServices.GetRequiredService<IPublisher>();

    [Fact]
    public async Task HeadersReachTheConsumerTheSameThroughTheOutboxAsAfterADirectPublish()
    {
        // Arrange
        await factory.WaitForTheBusAsync(CancellationToken);
        var direct = new ProbeCreatedIntegrationEvent(Guid.NewGuid());
        var relayed = new ProbeCreatedIntegrationEvent(Guid.NewGuid());

        // Act
        await Publisher.PublishAsync(direct, AddHeadersAsync, CancellationToken);
        await PublishInATransactionAsync(relayed);
        await WaitForTheRelayAsync();
        var directHeaders = await factory.Headers.WaitForAsync(direct.Id, Patience, CancellationToken);
        var relayedHeaders = await factory.Headers.WaitForAsync(relayed.Id, Patience, CancellationToken);

        // Assert
        foreach (var headers in new[] { directHeaders, relayedHeaders })
        {
            headers["customer"].ShouldBeOfType<JsonElement>().GetRawText().ShouldBe("""{"name":"Acme","level":3,"regions":["eu",null]}""");
            headers["tags"].ShouldBeOfType<JsonElement>().GetRawText().ShouldBe("""["vip",5000000000,1.5,true,{"source":"web"}]""");
            headers["batch"].ShouldBe("11111111-2222-3333-4444-555555555555");
            headers["day"].ShouldBe("2030-01-02T03:04:05+00:00");
            headers["position"].ShouldBe(5_000_000_000L);
            headers["total"].ShouldBe(42_949_672.96);
            headers["probe"].ShouldBeOfType<JsonElement>().EnumerateObject().Single().Value.GetGuid().ShouldBe(Guid.Empty);
        }
    }

    private static ValueTask AddHeadersAsync(IPublishContext context)
    {
        context.AddHeaders(PublishedHeaders);
        return ValueTask.CompletedTask;
    }

    private async Task PublishInATransactionAsync(ProbeCreatedIntegrationEvent message) =>
        await ScopedServices.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(async cancellationToken =>
        {
            await Publisher.PublishAsync(message, AddHeadersAsync, cancellationToken);
            return 0;
        }, CancellationToken);

    /// <summary>
    /// Waits until the relay is done with the only publish row, relayed or dead-lettered, and requires that no attempt
    /// failed.
    /// </summary>
    private async Task WaitForTheRelayAsync()
    {
        var database = ScopedServices.GetRequiredService<TestHostDbContext>();
        var polled = await Polling.WaitAsync(
            Patience,
            async cancellationToken => await database.OutboxMessages.AsNoTracking()
                .Where(message => message.Destination == OutboxDestination.Publish && (message.ProcessedOnUtc != null || message.FailedOnUtc != null))
                .SingleOrDefaultAsync(cancellationToken) is { } row
                    ? Result.Success(row)
                    : Result.Failure<OutboxMessage>(Error.Failure("Outbox.NotYet", "The relay is not done with the row yet.")),
            TimeSpan.FromMilliseconds(200),
            CancellationToken);

        polled.IsSuccess.ShouldBeTrue();
        polled.Value.Error.ShouldBeNull();
    }

    /// <summary>
    /// Boots the test host with its full composition: a database and a virtual host of its own on the shared containers.
    /// It adds a consume filter that records the headers of each probe event.
    /// </summary>
    public sealed class BrokerWebApplicationFactory(IntegrationTestContainerHost containerHost) : BaseWebApplicationFactory<Program>(containerHost)
    {
        public HeaderLog Headers { get; } = new();

        protected override bool ShouldUseContainer(ITestContainer container) => container is PostgreSqlTestContainer or IMessageBrokerTestContainer;

        protected override void ConfigureCustomWebHost(IWebHostBuilder builder) =>
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(Headers);
                services.AddScoped<IConsumeFilter<ProbeCreatedIntegrationEvent>, HeaderRecordingFilter>();
            });

        /// <summary>
        /// Waits until the bus has declared its topology: a publish before that reaches no queue.
        /// </summary>
        public Task WaitForTheBusAsync(CancellationToken cancellationToken)
            => Services.GetRequiredService<Vulthil.Messaging.ITransport>().WaitUntilReadyAsync(cancellationToken);
    }

    /// <summary>
    /// Records the headers each probe event is consumed with and completes a waiter when it is.
    /// </summary>
    public sealed class HeaderLog
    {
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource<IReadOnlyDictionary<string, object?>>> _headers = new();

        public void Record(Guid probeId, IReadOnlyDictionary<string, object?> headers) => Entry(probeId).TrySetResult(headers);

        public Task<IReadOnlyDictionary<string, object?>> WaitForAsync(Guid probeId, TimeSpan timeout, CancellationToken cancellationToken) =>
            Entry(probeId).Task.WaitAsync(timeout, cancellationToken);

        private TaskCompletionSource<IReadOnlyDictionary<string, object?>> Entry(Guid probeId) =>
            _headers.GetOrAdd(probeId, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    public sealed class HeaderRecordingFilter(HeaderLog headers) : IConsumeFilter<ProbeCreatedIntegrationEvent>
    {
        public Task ConsumeAsync(IMessageContext<ProbeCreatedIntegrationEvent> context, ConsumeDelegate<ProbeCreatedIntegrationEvent> next)
        {
            headers.Record(context.Message.Id, context.Headers);
            return next(context);
        }
    }
}
