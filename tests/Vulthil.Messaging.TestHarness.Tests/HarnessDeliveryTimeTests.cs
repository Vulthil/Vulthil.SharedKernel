using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Extensions.Testing;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.xUnit;

namespace Vulthil.Messaging.TestHarness.Tests;

/// <summary>
/// Pins how the harness holds a message with a delivery time on the registered <see cref="TimeProvider"/>: in the order
/// of the delivery times, across a stop of the transport, and until a reset drops it.
/// </summary>
public sealed class HarnessDeliveryTimeTests : BaseUnitTestCase
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly IHost _host;
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly ReminderProbe _probe = new();

    private ITestHarness Harness => _host.Services.GetRequiredService<ITestHarness>();
    private ITransport Transport => _host.Services.GetRequiredService<ITransport>();

    public HarnessDeliveryTimeTests()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        builder.Services.AddSingleton(_probe);
        builder.AddMessaging(messaging =>
        {
            messaging.ConfigureQueue("reminders", queue => queue.AddConsumer<ReminderConsumer>());
            messaging.ConfigureQueue("other-reminders", queue => queue.AddConsumer<OtherReminderConsumer>());
            messaging.UseTestHarness();
        });
        _host = builder.Build();
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _probe.Release();
        _host.Dispose();
        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task APublishedMessageIsCapturedAtOnceAndConsumedWhenTheClockReachesItsDeliveryTime()
    {
        // Arrange
        var deliveryTime = _timeProvider.GetUtcNow().AddMinutes(1);
        await PublishAsync("pay", deliveryTime);
        _timeProvider.Advance(TimeSpan.FromSeconds(59));
        var consumedBeforeTheTime = Harness.Consumed<Reminder>().Count;

        // Act
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        consumedBeforeTheTime.ShouldBe(0);
        Harness.Published<Reminder>().ShouldHaveSingleItem().DeliveryTime.ShouldBe(deliveryTime);
        Harness.Consumed<Reminder>().Count.ShouldBe(2);
    }

    [Fact]
    public async Task ASentMessageIsConsumedOnlyFromItsQueueWhenTheClockReachesItsDeliveryTime()
    {
        // Arrange
        var deliveryTime = _timeProvider.GetUtcNow().AddMinutes(1);
        await SendAsync("pay", deliveryTime);
        var consumedBeforeTheTime = Harness.Consumed<Reminder>().Count;

        // Act
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        consumedBeforeTheTime.ShouldBe(0);
        Harness.Sent<Reminder>().ShouldHaveSingleItem().DeliveryTime.ShouldBe(deliveryTime);
        _probe.Values.ShouldBe(["pay"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-60)]
    public async Task AMessageWhoseDeliveryTimeIsNotInTheFutureIsConsumedDuringThePublish(int seconds)
    {
        // Act
        await PublishAsync("pay", _timeProvider.GetUtcNow().AddSeconds(seconds));

        // Assert
        _probe.Values.ShouldBe(["pay"]);
    }

    [Fact]
    public async Task OneMoveOfTheClockDeliversTheMessagesInTheOrderOfTheirDeliveryTimes()
    {
        // Arrange
        var start = _timeProvider.GetUtcNow();
        await PublishAsync("third", start.AddMinutes(3));
        await PublishAsync("first", start.AddMinutes(1));
        await PublishAsync("second", start.AddMinutes(2));
        await PublishAsync("second again", start.AddMinutes(2));
        await PublishAsync("without a time", deliveryTime: null);

        // Act
        _timeProvider.Advance(TimeSpan.FromHours(1));
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        _probe.Values.ShouldBe(["without a time", "first", "second", "second again", "third"]);
    }

    [Fact]
    public async Task AMessageThatWaitsLongerThanATimerCanIsStillConsumedAtItsTime()
    {
        // Arrange
        await PublishAsync("renew", _timeProvider.GetUtcNow().AddDays(400));
        _timeProvider.Advance(TimeSpan.FromDays(399));
        var consumedBeforeTheTime = _probe.Values.Count;

        // Act
        _timeProvider.Advance(TimeSpan.FromDays(1));
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        consumedBeforeTheTime.ShouldBe(0);
        _probe.Values.ShouldBe(["renew"]);
    }

    [Fact]
    public async Task WaitForDueMessagesWaitsForAConsumerThatStillRunsButNotForAMessageOfALaterTime()
    {
        // Arrange
        _probe.Block();
        await PublishAsync("now", _timeProvider.GetUtcNow().AddMinutes(1));
        await PublishAsync("later", _timeProvider.GetUtcNow().AddMinutes(10));
        _timeProvider.Advance(TimeSpan.FromMinutes(1));

        // Act
        var wait = Harness.WaitForDueMessagesAsync(CancellationToken);
        var completedWhileTheConsumerRan = wait.IsCompleted;
        _probe.Release();
        await wait.WaitAsync(Patience, CancellationToken);

        // Assert
        completedWhileTheConsumerRan.ShouldBeFalse();
        _probe.Values.ShouldBe(["now"]);
    }

    [Fact]
    public async Task TheExceptionOfAStubIsThrownByTheNextWaitBecauseThePublishIsLongComplete()
    {
        // Arrange
        Harness.Handle<Reminder>(context => throw new InvalidOperationException(context.Message.Value));
        await PublishAsync("one", _timeProvider.GetUtcNow().AddMinutes(1));
        await PublishAsync("two", _timeProvider.GetUtcNow().AddMinutes(2));
        await PublishAsync("three", _timeProvider.GetUtcNow().AddMinutes(3));

        // Act
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        var single = await Should.ThrowAsync<InvalidOperationException>(() => Harness.WaitForDueMessagesAsync(CancellationToken));
        _timeProvider.Advance(TimeSpan.FromMinutes(2));
        var several = await Should.ThrowAsync<AggregateException>(() => Harness.WaitForDueMessagesAsync(CancellationToken));

        // Assert
        single.Message.ShouldBe("one");
        several.InnerExceptions.Select(exception => exception.Message).ShouldBe(["two", "three"]);
        await Harness.WaitForDueMessagesAsync(CancellationToken);
    }

    [Fact]
    public async Task ATokenThatIsCanceledAfterThePublishDoesNotEndTheLaterDelivery()
    {
        // Arrange
        using var publish = new CancellationTokenSource();
        await PublishAsync("pay", _timeProvider.GetUtcNow().AddMinutes(1), publish.Token);
        await publish.CancelAsync();

        // Act
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        _probe.Values.ShouldBe(["pay"]);
    }

    [Fact]
    public async Task APublishWithACanceledTokenHoldsNoMessage()
    {
        // Act
        await Should.ThrowAsync<OperationCanceledException>(
            () => PublishAsync("pay", _timeProvider.GetUtcNow().AddMinutes(1), new CancellationToken(canceled: true)));
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        _probe.Values.ShouldBeEmpty();
    }

    [Fact]
    public async Task AMessageThatBecomesDueWhileTheTransportIsStoppedIsConsumedAfterTheNextStart()
    {
        // Arrange
        await Transport.StartAsync(CancellationToken);
        await PublishAsync("pay", _timeProvider.GetUtcNow().AddMinutes(1));
        await Transport.StopAsync(CancellationToken);
        _timeProvider.Advance(TimeSpan.FromMinutes(5));
        await Harness.WaitForDueMessagesAsync(CancellationToken);
        var consumedWhileStopped = _probe.Values.Count;

        // Act
        await Transport.StartAsync(CancellationToken);
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        consumedWhileStopped.ShouldBe(0);
        _probe.Values.ShouldBe(["pay"]);
    }

    [Fact]
    public async Task AStopWaitsForTheDeliveryThatRunsAndStartsNoOther()
    {
        // Arrange
        _probe.Block();
        await PublishAsync("one", _timeProvider.GetUtcNow().AddMinutes(1));
        await PublishAsync("two", _timeProvider.GetUtcNow().AddMinutes(1));
        _timeProvider.Advance(TimeSpan.FromMinutes(1));

        // Act
        var stop = Transport.StopAsync(CancellationToken);
        var stoppedWhileTheConsumerRan = stop.IsCompleted;
        _probe.Release();
        await stop.WaitAsync(Patience, CancellationToken);

        // Assert
        stoppedWhileTheConsumerRan.ShouldBeFalse();
        _probe.Values.ShouldBe(["one"]);
    }

    [Fact]
    public async Task AStopReturnsAtItsDeadlineAlsoWhenADeliveryStillRuns()
    {
        // Arrange
        _probe.Block();
        await PublishAsync("pay", _timeProvider.GetUtcNow().AddMinutes(1));
        _timeProvider.Advance(TimeSpan.FromMinutes(1));

        // Act
        await Transport.StopAsync(new CancellationToken(canceled: true)).WaitAsync(Patience, CancellationToken);

        // Assert
        _probe.Values.ShouldBeEmpty();
    }

    [Fact]
    public async Task AResetDropsTheMessagesThatWaitAndEndsTheDeliveryThatRuns()
    {
        // Arrange
        _probe.Block();
        await PublishAsync("running", _timeProvider.GetUtcNow().AddMinutes(1));
        await PublishAsync("waiting", _timeProvider.GetUtcNow().AddMinutes(2));
        _timeProvider.Advance(TimeSpan.FromMinutes(1));

        // Act
        await ResetAsync();
        _timeProvider.Advance(TimeSpan.FromMinutes(5));
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        _probe.Values.ShouldBeEmpty();
        Harness.Published<Reminder>().ShouldBeEmpty();
        Harness.Consumed<Reminder>().ShouldBeEmpty();
    }

    [Fact]
    public async Task AMessageThatIsPublishedAfterAResetIsConsumedAtItsTime()
    {
        // Arrange
        await PublishAsync("before", _timeProvider.GetUtcNow().AddMinutes(1));
        await ResetAsync();
        await PublishAsync("after", _timeProvider.GetUtcNow().AddMinutes(1));

        // Act
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        _probe.Values.ShouldBe(["after"]);
    }

    [Fact]
    public async Task ClearKeepsTheMessagesThatWait()
    {
        // Arrange
        await PublishAsync("pay", _timeProvider.GetUtcNow().AddMinutes(1));

        // Act
        Harness.Clear();
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        _probe.Values.ShouldBe(["pay"]);
    }

    [Fact]
    public async Task ARequestWithADeliveryTimeIsRefused()
    {
        // Arrange
        var requester = _host.Services.GetRequiredService<IRequester>();

        // Act & Assert
        await Should.ThrowAsync<NotSupportedException>(() => requester.RequestAsync<Reminder, Reminder>(new Reminder("pay"), context =>
        {
            context.SetDeliveryTime(_timeProvider.GetUtcNow().AddMinutes(1));
            return ValueTask.CompletedTask;
        }, CancellationToken));
        Harness.Requested<Reminder>().ShouldBeEmpty();
    }

    private async Task PublishAsync(string value, DateTimeOffset? deliveryTime, CancellationToken? cancellationToken = null)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPublisher>()
            .PublishAsync(new Reminder(value), context => SetDeliveryTime(context, deliveryTime), cancellationToken ?? CancellationToken);
    }

    private async Task SendAsync(string value, DateTimeOffset? deliveryTime)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var endpoint = await scope.ServiceProvider.GetRequiredService<ISendEndpointProvider>().GetSendEndpointAsync(new Uri("queue:reminders"), CancellationToken);
        await endpoint.SendAsync(new Reminder(value), context => SetDeliveryTime(context, deliveryTime), CancellationToken);
    }

    private static ValueTask SetDeliveryTime(IPublishContext context, DateTimeOffset? deliveryTime)
    {
        if (deliveryTime is { } time)
        {
            context.SetDeliveryTime(time);
        }

        return ValueTask.CompletedTask;
    }

    private async Task ResetAsync()
    {
        foreach (var state in _host.Services.GetServices<IResettableTestState>())
        {
            await state.ResetAsync(CancellationToken).AsTask().WaitAsync(Patience, CancellationToken);
        }
    }

    public sealed record Reminder(string Value);

    public sealed class ReminderConsumer(ReminderProbe probe) : IConsumer<Reminder>
    {
        public Task ConsumeAsync(IMessageContext<Reminder> messageContext, CancellationToken cancellationToken = default)
            => probe.RunAsync(messageContext.Message.Value, cancellationToken);
    }

    public sealed class OtherReminderConsumer : IConsumer<Reminder>
    {
        public Task ConsumeAsync(IMessageContext<Reminder> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    public sealed class ReminderProbe
    {
        private readonly ConcurrentQueue<string> _values = new();
        private TaskCompletionSource? _gate;

        public IReadOnlyList<string> Values => [.. _values];

        public void Block() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate?.TrySetResult();

        public async Task RunAsync(string value, CancellationToken cancellationToken)
        {
            if (_gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            _values.Enqueue(value);
        }
    }
}
