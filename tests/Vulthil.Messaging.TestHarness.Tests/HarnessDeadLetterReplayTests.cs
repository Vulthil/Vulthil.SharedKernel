using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Extensions.Testing;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.xUnit;

namespace Vulthil.Messaging.TestHarness.Tests;

/// <summary>
/// Pins what an application's <see cref="IDeadLetterReplayer"/> does over the harness: it delivers the messages that a queue
/// with a dead-letter queue gave up on to that queue again, by the rules of the broker transport.
/// </summary>
public sealed class HarnessDeadLetterReplayTests : BaseUnitTestCase
{
    private readonly IHost _host;
    private readonly ConsumerSwitch _switch = new();

    private ITestHarness Harness => _host.Services.GetRequiredService<ITestHarness>();
    private IPublisher Publisher => _host.Services.GetRequiredService<IPublisher>();
    private IDeadLetterReplayer Replayer => _host.Services.GetRequiredService<IDeadLetterReplayer>();

    public HarnessDeadLetterReplayTests()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddMessaging(messaging =>
        {
            messaging.ConfigureQueue("orders", queue =>
            {
                queue.AddConsumer<SteadyConsumer>();
                queue.AddConsumer<SwitchedConsumer>(consumer => consumer.UseRetry(retry => retry.Immediate(1)));
                queue.UseDeadLetterQueue();
            });
            messaging.ConfigureQueue("audit", queue => queue.AddConsumer<AuditConsumer>());
            messaging.UseTestHarness();
        });
        builder.Services.AddSingleton(_switch);
        _host = builder.Build();
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _host.Dispose();
        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task AReplayRunsEveryConsumerOfThatQueueAgainAndNoOtherQueue()
    {
        // Arrange
        await Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken);
        _switch.Runs.Clear();
        _switch.Fails = false;

        // Act
        var replayed = await Replayer.ReplayAsync("orders", cancellationToken: CancellationToken);
        var replayedAgain = await Replayer.ReplayAsync("orders", cancellationToken: CancellationToken);

        // Assert
        replayed.ShouldBe(1);
        replayedAgain.ShouldBe(0);
        _switch.Runs.ShouldBe(["steady:0", "switched:0"]);
    }

    [Fact]
    public async Task AMessageThatFailsAgainGetsItsFullRetryBudgetAndStaysForTheNextReplay()
    {
        // Arrange
        await Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken);
        _switch.Runs.Clear();

        // Act
        var replayed = await Replayer.ReplayAsync("orders", cancellationToken: CancellationToken);

        // Assert
        replayed.ShouldBe(1);
        _switch.Runs.ShouldBe(["steady:0", "switched:0", "switched:1"]);
        (await Replayer.ReplayAsync("orders", cancellationToken: CancellationToken)).ShouldBe(1);
    }

    [Fact]
    public async Task AMaximumReplaysTheOldestMessagesOnly()
    {
        // Arrange
        await Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken);
        await Publisher.PublishAsync(new OrderPlaced("A-2"), CancellationToken);
        Harness.Clear();
        _switch.Fails = false;

        // Act
        var replayed = await Replayer.ReplayAsync("orders", maximum: 1, CancellationToken);

        // Assert
        replayed.ShouldBe(1);
        Harness.Consumed<OrderPlaced>().Select(captured => captured.Message.OrderId).Distinct().ShouldBe(["A-1"]);
    }

    [Fact]
    public async Task ResettingTheTestStateRemovesTheDeadLetteredMessages()
    {
        // Arrange
        await Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken);

        // Act
        await _host.Services.GetRequiredService<IResettableTestState>().ResetAsync(CancellationToken);

        // Assert
        (await Replayer.ReplayAsync("orders", cancellationToken: CancellationToken)).ShouldBe(0);
    }

    [Fact]
    public async Task AQueueWithoutADeadLetterQueueAndAnUnknownQueueGiveTheErrorsOfTheBrokerTransport()
    {
        // Act
        var withoutDeadLetterQueue = await Should.ThrowAsync<InvalidOperationException>(() => Replayer.ReplayAsync("audit", cancellationToken: CancellationToken));
        var unknown = await Should.ThrowAsync<ArgumentException>(() => Replayer.ReplayAsync("unknown", cancellationToken: CancellationToken));

        // Assert
        withoutDeadLetterQueue.Message.ShouldContain("'audit' has no dead-letter queue");
        unknown.ParamName.ShouldBe("queueName");
    }

    [Fact]
    public void ReplaceTransportWithTestHarnessReplacesTheReplayerOfAnotherTransport()
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddMessaging(_ => { });
        builder.Services.AddSingleton(Mock.Of<IDeadLetterReplayer>());

        // Act
        builder.Services.ReplaceTransportWithTestHarness();

        // Assert
        using var host = builder.Build();
        host.Services.GetServices<IDeadLetterReplayer>().ShouldHaveSingleItem().ShouldBeOfType<InMemoryTransport>();
    }

    public sealed record OrderPlaced(string OrderId);

    public sealed class ConsumerSwitch
    {
        public bool Fails { get; set; } = true;

        public Collection<string> Runs { get; } = [];
    }

    public sealed class SteadyConsumer(ConsumerSwitch consumerSwitch) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
        {
            consumerSwitch.Runs.Add($"steady:{messageContext.RetryCount}");
            return Task.CompletedTask;
        }
    }

    public sealed class SwitchedConsumer(ConsumerSwitch consumerSwitch) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
        {
            consumerSwitch.Runs.Add($"switched:{messageContext.RetryCount}");
            return consumerSwitch.Fails ? throw new InvalidOperationException("The consumer is switched to fail.") : Task.CompletedTask;
        }
    }

    public sealed class AuditConsumer(ConsumerSwitch consumerSwitch) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
        {
            consumerSwitch.Runs.Add($"audit:{messageContext.RetryCount}");
            return Task.CompletedTask;
        }
    }
}
