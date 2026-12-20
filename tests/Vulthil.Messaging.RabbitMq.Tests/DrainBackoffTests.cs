using System.Text.Json;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class DrainBackoffTests : BaseUnitTestCase
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 40)]
    [InlineData(5, 60)]
    [InlineData(100, 60)]
    public void TheRetryDelayDoublesAfterEachFailedDrainUpToOneHour(int failedDrains, int minutes)
    {
        // Arrange
        var backoff = new DrainBackoff(failedDrains, Now);

        // Act
        var retryDelay = backoff.RetryDelay;

        // Assert
        retryDelay.ShouldBe(TimeSpan.FromMinutes(minutes));
    }

    [Fact]
    public void ABackoffAfterAnotherCountsOneMoreFailedDrainAndWaitsFromNow()
    {
        // Arrange
        var previous = new DrainBackoff(2, Now.AddHours(-1));

        // Act
        var backoff = DrainBackoff.After(previous, Now);

        // Assert
        backoff.ShouldBe(new DrainBackoff(3, Now.AddMinutes(20)));
    }

    [Fact]
    public void ABackoffReadsBackFromItsArgumentsAsTheManagementApiListsThem()
    {
        // Arrange
        var backoff = DrainBackoff.After(previous: null, Now);
        var listed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(backoff.ToArguments()))!;

        // Act
        var read = DrainBackoff.FromArguments(listed);

        // Assert
        read.ShouldBe(backoff);
    }

    [Fact]
    public void TheBrokerDeletesTheBackoffOneHourAfterItEnds()
    {
        // Arrange
        var backoff = DrainBackoff.After(previous: null, Now);

        // Act
        var arguments = backoff.ToArguments();

        // Assert
        arguments["x-expires"].ShouldBe((long)TimeSpan.FromMinutes(65).TotalMilliseconds);
    }

    [Fact]
    public void ArgumentsWithoutABackoffReadAsNone()
    {
        // Arrange
        var listed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"x-queue-type":"quorum","failed-drains":"one"}""")!;

        // Act
        var read = DrainBackoff.FromArguments(listed);

        // Assert
        read.ShouldBeNull();
    }
}
