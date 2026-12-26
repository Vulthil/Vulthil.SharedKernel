using OpenTelemetry.Metrics;

namespace Vulthil.Messaging;

/// <summary>
/// Extension methods for subscribing a <see cref="MeterProviderBuilder"/> to the message delivery metrics.
/// </summary>
public static class MeterProviderBuilderExtensions
{
    /// <summary>
    /// Subscribes the meter provider to the <see cref="System.Diagnostics.Metrics.Meter"/> that records message
    /// deliveries (the <c>vulthil.messaging.*</c> counters), so they are collected without hard-coding the meter name.
    /// </summary>
    /// <param name="builder">The meter provider builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static MeterProviderBuilder AddVulthilMessagingInstrumentation(this MeterProviderBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddMeter(MessagingTelemetry.MeterName);
    }
}
