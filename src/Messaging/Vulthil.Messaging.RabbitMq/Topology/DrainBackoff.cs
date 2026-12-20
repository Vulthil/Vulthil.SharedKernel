using System.Globalization;
using System.Text.Json;

namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// The back-off after a drain that did not end in time. The bus keeps it in the arguments of a queue on the broker (see
/// <see cref="RabbitMqQueueTopology.DrainBackoffQueueName"/>), so every process that checks the queue waits for it, also
/// after a restart.
/// </summary>
/// <param name="FailedDrains">The count of drains in a row that did not end in time.</param>
/// <param name="RetryAt">The time from which a drain may start again.</param>
internal sealed record DrainBackoff(int FailedDrains, DateTimeOffset RetryAt)
{
    private const string ExpiresArgument = "x-expires";
    private const string FailedDrainsArgument = "failed-drains";
    private const string RetryAtArgument = "drain-retry-at";
    private const string RetryAtFormat = "O";

    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets the wait after the last failed drain: <see cref="FirstRetryDelay"/> after the first one, and twice as long
    /// after each further one, up to <see cref="MaxRetryDelay"/>, so a queue that never becomes idle does not keep its new
    /// messages in the holding queue for most of the time.
    /// </summary>
    public TimeSpan RetryDelay => RetryDelayAfter(FailedDrains);

    /// <summary>
    /// Returns the back-off after one more failed drain.
    /// </summary>
    public static DrainBackoff After(DrainBackoff? previous, DateTimeOffset now)
    {
        var failedDrains = (previous?.FailedDrains ?? 0) + 1;
        return new DrainBackoff(failedDrains, now + RetryDelayAfter(failedDrains));
    }

    /// <summary>
    /// Reads the back-off from the arguments of the queue, or returns <see langword="null"/> when they hold none.
    /// </summary>
    public static DrainBackoff? FromArguments(IReadOnlyDictionary<string, JsonElement> arguments) =>
        arguments.TryGetValue(FailedDrainsArgument, out var failedDrains)
        && failedDrains.ValueKind == JsonValueKind.Number
        && failedDrains.TryGetInt32(out var count)
        && count > 0
        && arguments.TryGetValue(RetryAtArgument, out var retryAt)
        && retryAt.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParseExact(retryAt.GetString(), RetryAtFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? new DrainBackoff(count, at)
            : null;

    /// <summary>
    /// Returns the arguments of the queue that holds the back-off.
    /// </summary>
    /// <remarks>
    /// The broker deletes the queue <see cref="MaxRetryDelay"/> after the back-off ends, so a drain that fails again soon
    /// after still doubles the wait, and a queue that is re-created by hand does not keep its back-off for ever. The
    /// lease runs from the declare: the bus reads the queue only through the management API, which does not renew it.
    /// </remarks>
    public Dictionary<string, object?> ToArguments() => new()
    {
        [ExpiresArgument] = (long)(RetryDelay + MaxRetryDelay).TotalMilliseconds,
        [FailedDrainsArgument] = FailedDrains,
        [RetryAtArgument] = RetryAt.ToString(RetryAtFormat, CultureInfo.InvariantCulture),
    };

    private static TimeSpan RetryDelayAfter(int failedDrains) =>
        TimeSpan.FromTicks(Math.Min(FirstRetryDelay.Ticks << Math.Min(failedDrains - 1, 10), MaxRetryDelay.Ticks));
}
