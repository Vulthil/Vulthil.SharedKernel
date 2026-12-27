using Microsoft.Extensions.DependencyInjection;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Outbox.Tests;

public sealed class OutboxDeadLetterReplayerTests : BaseUnitTestCase
{
    private static readonly DateTimeOffset Now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _timeProvider = new(Now);
    private readonly Mock<IOutboxStore> _storeMock = new();
    private readonly Mock<IOutboxDeadLetterStore> _deadLetterStoreMock;
    private readonly Lazy<OutboxDeadLetterReplayer> _lazyTarget;

    private OutboxDeadLetterReplayer Target => _lazyTarget.Value;

    public OutboxDeadLetterReplayerTests()
    {
        _deadLetterStoreMock = _storeMock.As<IOutboxDeadLetterStore>();
        Use<TimeProvider>(_timeProvider);
        UseStore(_storeMock.Object);
        _lazyTarget = new(CreateInstance<OutboxDeadLetterReplayer>);
    }

    [Fact]
    public async Task ReplayAllResetsBatchesUntilNoRowIsLeftAndWakesTheRelayOnce()
    {
        // Arrange
        _deadLetterStoreMock
            .SetupSequence(store => store.ResetDeadLetteredAsync(It.IsAny<DateTimeOffset>(), OutboxDeadLetterReplayer.BatchSize, CancellationToken))
            .ReturnsAsync(OutboxDeadLetterReplayer.BatchSize)
            .ReturnsAsync(3)
            .ReturnsAsync(0);

        // Act
        var replayed = await Target.ReplayAllAsync(CancellationToken);

        // Assert
        replayed.ShouldBe(OutboxDeadLetterReplayer.BatchSize + 3);
        GetMock<IOutboxSignal>().Verify(signal => signal.Notify(), Times.Once);
    }

    [Fact]
    public async Task ReplayAllKeepsItsStartTimeAsTheLimitSoARowThatFailsAgainIsNotResetAgain()
    {
        // Arrange
        var limits = new List<DateTimeOffset>();
        _deadLetterStoreMock
            .Setup(store => store.ResetDeadLetteredAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTimeOffset limit, int _, CancellationToken _) =>
            {
                limits.Add(limit);
                _timeProvider.Advance(TimeSpan.FromMinutes(1));
                return limits.Count < 3 ? 1 : 0;
            });

        // Act
        await Target.ReplayAllAsync(CancellationToken);

        // Assert
        limits.ShouldBe([Now, Now, Now]);
    }

    [Fact]
    public async Task ReplayByIdResetsTheIdsInBatches()
    {
        // Arrange
        var ids = Enumerable.Range(0, OutboxDeadLetterReplayer.BatchSize + 1).Select(_ => Guid.NewGuid()).ToList();
        var batches = new List<IReadOnlyCollection<Guid>>();
        _deadLetterStoreMock
            .Setup(store => store.ResetDeadLetteredAsync(It.IsAny<IReadOnlyCollection<Guid>>(), CancellationToken))
            .ReturnsAsync((IReadOnlyCollection<Guid> batch, CancellationToken _) =>
            {
                batches.Add(batch);
                return batch.Count;
            });

        // Act
        var replayed = await Target.ReplayAsync(ids, CancellationToken);

        // Assert
        replayed.ShouldBe(ids.Count);
        batches.Select(batch => batch.Count).ShouldBe([OutboxDeadLetterReplayer.BatchSize, 1]);
        batches.SelectMany(batch => batch).ShouldBe(ids);
        GetMock<IOutboxSignal>().Verify(signal => signal.Notify(), Times.Once);
    }

    [Fact]
    public async Task AReplayThatResetsNothingDoesNotWakeTheRelay()
    {
        // Act
        var replayed = await Target.ReplayAsync([Guid.NewGuid()], CancellationToken);

        // Assert
        replayed.ShouldBe(0);
        GetMock<IOutboxSignal>().Verify(signal => signal.Notify(), Times.Never);
    }

    [Fact]
    public async Task AReplayThatFailsAfterABatchStillWakesTheRelayForThatBatch()
    {
        // Arrange
        _deadLetterStoreMock
            .SetupSequence(store => store.ResetDeadLetteredAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1)
            .ThrowsAsync(new TimeoutException());

        // Act
        await Should.ThrowAsync<TimeoutException>(() => Target.ReplayAllAsync(CancellationToken));

        // Assert
        GetMock<IOutboxSignal>().Verify(signal => signal.Notify(), Times.Once);
    }

    [Fact]
    public async Task AStoreThatCannotResetDeadLetteredRowsGivesAClearError()
    {
        // Arrange
        UseStore(new InMemoryRelayStore(messageCount: 0));

        // Act
        var exception = await Should.ThrowAsync<NotSupportedException>(() => Target.ReplayAllAsync(CancellationToken));

        // Assert
        exception.Message.ShouldContain(nameof(InMemoryRelayStore));
        exception.Message.ShouldContain(nameof(IOutboxDeadLetterStore));
    }

    private void UseStore(IOutboxStore store)
    {
        var provider = new ServiceCollection().AddScoped(_ => store).BuildServiceProvider();
        Use(provider.GetRequiredService<IServiceScopeFactory>());
    }
}
