using Microsoft.Extensions.Diagnostics.HealthChecks;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqBusHealthCheckTests : BaseUnitTestCase
{
    private readonly RabbitMqBusStartupStatus _startupStatus = new();
    private readonly RabbitMqConsumerChannelStatus _channelStatus = new();
    private readonly Lazy<RabbitMqBusHealthCheck> _lazyTarget;
    private RabbitMqBusHealthCheck Target => _lazyTarget.Value;

    public RabbitMqBusHealthCheckTests()
    {
        Use(_startupStatus);
        Use(_channelStatus);
        _lazyTarget = new(CreateInstance<RabbitMqBusHealthCheck>);
    }

    private Task<HealthCheckResult> CheckAsync() => Target.CheckHealthAsync(new HealthCheckContext(), CancellationToken);

    [Fact]
    public async Task ABusThatIsStartingIsUnhealthy()
    {
        // Act
        var result = await CheckAsync();

        // Assert
        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldBe("RabbitMQ bus is starting.");
    }

    [Fact]
    public async Task AStartedBusIsHealthy()
    {
        // Arrange
        _startupStatus.MarkStarted();

        // Act
        var result = await CheckAsync();

        // Assert
        result.Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task AStartedBusWithAClosedConsumerChannelIsUnhealthyAndNamesTheChannel()
    {
        // Arrange
        _startupStatus.MarkStarted();
        _channelStatus.ReportClosed("orders", 1);

        // Act
        var result = await CheckAsync();

        // Assert
        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldNotBeNull().ShouldContain("queue 'orders' channel 1");
    }

    [Fact]
    public async Task AConsumerChannelThatIsOpenAgainMakesTheBusHealthyAgain()
    {
        // Arrange
        _startupStatus.MarkStarted();
        _channelStatus.ReportClosed("orders", 1);
        _channelStatus.ReportOpen("orders", 1);

        // Act
        var result = await CheckAsync();

        // Assert
        result.Status.ShouldBe(HealthStatus.Healthy);
    }
}
