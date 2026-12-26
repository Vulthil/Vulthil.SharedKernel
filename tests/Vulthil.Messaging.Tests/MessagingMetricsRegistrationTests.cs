using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.Tests;

public sealed class MessagingMetricsRegistrationTests : BaseUnitTestCase
{
    private readonly HostApplicationBuilder _builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());

    [Fact]
    public void AddMessagingCollectsTheDeliveryCountersByDefault()
    {
        // Arrange
        using var exporter = new MetricNameExporter();
        using var reader = new BaseExportingMetricReader(exporter);
        _builder.AddMessaging(_ => { });
        _builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddReader(reader));
        using var services = _builder.Services.BuildServiceProvider();
        var meterProvider = services.GetRequiredService<MeterProvider>();
        var handler = new DeliveryHandlerFactory().ForConsumer(typeof(TestConsumer), typeof(TestMessage), retryPolicy: null);

        // Act
        MessagingTelemetry.RecordConsumed(handler);
        meterProvider.ForceFlush();

        // Assert
        exporter.Names.ShouldContain("vulthil.messaging.consumed");
    }

    [Fact]
    public void TheCountersAreNotRegisteredWhenDisabledInCode()
    {
        // Act
        _builder.AddMessaging(messaging => messaging.ConfigureMessagingOptions(options => options.EnableMetrics = false));

        // Assert
        _builder.Services.ShouldNotContain(descriptor => descriptor.ServiceType == typeof(MeterProvider));
    }

    [Fact]
    public void TheCountersAreNotRegisteredWhenDisabledInConfiguration()
    {
        // Arrange
        _builder.Configuration["Messaging:Options:EnableMetrics"] = "false";

        // Act
        _builder.AddMessaging(_ => { });

        // Assert
        _builder.Services.ShouldNotContain(descriptor => descriptor.ServiceType == typeof(MeterProvider));
    }

    public sealed record TestMessage;

    public sealed class TestConsumer : IConsumer<TestMessage>
    {
        public Task ConsumeAsync(IMessageContext<TestMessage> messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class MetricNameExporter : BaseExporter<Metric>
    {
        private readonly List<string> _names = [];

        public IReadOnlyList<string> Names => _names;

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                _names.Add(metric.Name);
            }

            return ExportResult.Success;
        }
    }
}
