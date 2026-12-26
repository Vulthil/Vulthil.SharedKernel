using System.Diagnostics.Metrics;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging;

/// <summary>
/// Holds the <see cref="System.Diagnostics.Metrics.Meter"/> and instruments for message delivery metrics. The
/// <see cref="DeliveryDispatcher"/> records them, so every transport that dispatches through it emits them.
/// </summary>
public static class MessagingTelemetry
{
    /// <summary>
    /// Meter name for message delivery metrics. Subscribe to it on a <c>MeterProviderBuilder</c> with
    /// <c>AddVulthilMessagingInstrumentation()</c>.
    /// </summary>
    public const string MeterName = "Vulthil.Messaging";

    internal const string ConsumerTag = "vulthil.messaging.consumer";
    internal const string ErrorTypeTag = "error.type";

    internal static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> _consumed = Meter.CreateCounter<long>(
        "vulthil.messaging.consumed", unit: "{message}", description: "Messages that a consumer completed.");
    private static readonly Counter<long> _retried = Meter.CreateCounter<long>(
        "vulthil.messaging.retried", unit: "{message}", description: "Failed consumer attempts that are followed by a retry.");
    private static readonly Counter<long> _faulted = Meter.CreateCounter<long>(
        "vulthil.messaging.faulted", unit: "{message}", description: "Messages that a consumer failed for good, or requests that it answered with a fault.");

    internal static void RecordConsumed(DeliveryHandler handler) => _consumed.Add(1, Consumer(handler));

    internal static void RecordRetried(DeliveryHandler handler, Exception exception) =>
        _retried.Add(1, Consumer(handler), ErrorType(exception));

    internal static void RecordFaulted(DeliveryHandler handler, Exception exception) =>
        _faulted.Add(1, Consumer(handler), ErrorType(exception));

    private static KeyValuePair<string, object?> Consumer(DeliveryHandler handler) => new(ConsumerTag, handler.Identity);

    private static KeyValuePair<string, object?> ErrorType(Exception exception) => new(ErrorTypeTag, exception.GetType().FullName);
}
