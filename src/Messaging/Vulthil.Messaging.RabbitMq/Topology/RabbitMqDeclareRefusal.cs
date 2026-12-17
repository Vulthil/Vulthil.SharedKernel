using RabbitMQ.Client.Exceptions;

namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// Recognizes the broker's refusal of a declare with <c>406 PRECONDITION_FAILED</c>, which it sends when the queue or
/// exchange exists with other settings. RabbitMQ and LavinMQ both name the entity in the reply text, and RabbitMQ also
/// names the setting that differs and both values, so the reply text is the reason to log.
/// </summary>
internal static class RabbitMqDeclareRefusal
{
    private const ushort PreconditionFailed = 406;

    public static bool IsRefusal(OperationInterruptedException exception) =>
        exception.ShutdownReason?.ReplyCode == PreconditionFailed;

    public static string ReasonOf(OperationInterruptedException exception) =>
        exception.ShutdownReason?.ReplyText ?? exception.Message;

    /// <summary>
    /// Runs <paramref name="declare"/>. When the broker refuses it, <paramref name="explain"/> gets the broker's reason
    /// before the refusal is thrown on, so the log says what differs and how to fix it.
    /// </summary>
    public static async Task DeclareOrExplainAsync(Func<Task> declare, Action<string> explain)
    {
        try
        {
            await declare().ConfigureAwait(false);
        }
        catch (OperationInterruptedException exception) when (IsRefusal(exception))
        {
            explain(ReasonOf(exception));
            throw;
        }
    }
}
