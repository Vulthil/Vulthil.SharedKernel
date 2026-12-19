using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqTransportOptionsValidationTests : BaseUnitTestCase
{
    private static RabbitMqTransportOptions ResolveOptions(TimeSpan topologyCheckInterval)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddMessaging(messaging => messaging.UseRabbitMq(
            configureTransport: options => options.TopologyCheckInterval = topologyCheckInterval));
        using var provider = builder.Services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<RabbitMqTransportOptions>>().Value;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(50 * 24 * 60)]
    public void ATopologyCheckIntervalOutsideTheRangeFailsValidation(int minutes)
    {
        // Act
        var resolve = () => ResolveOptions(TimeSpan.FromMinutes(minutes));

        // Assert
        resolve.ShouldThrow<OptionsValidationException>().Message
            .ShouldContain(nameof(RabbitMqTransportOptions.TopologyCheckInterval));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(49 * 24 * 60)]
    public void ATopologyCheckIntervalInsideTheRangePassesValidation(int minutes)
    {
        // Act
        var options = ResolveOptions(TimeSpan.FromMinutes(minutes));

        // Assert
        options.TopologyCheckInterval.ShouldBe(TimeSpan.FromMinutes(minutes));
    }
}
