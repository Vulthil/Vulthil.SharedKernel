using Vulthil.Results;

namespace Vulthil.SharedKernel.Http;

/// <summary>
/// Finds out whether an exception of a request means that the service gave no answer.
/// </summary>
internal static class ConnectionFailures
{
    // The .NET resilience handler lets the exceptions of Polly out. The package does not depend on Polly, because many
    // clients do not use it, so it knows these exceptions by name.
    private const string PollyTimeout = "Polly.Timeout.TimeoutRejectedException";
    private const string PollyRejection = "Polly.ExecutionRejectedException";

    /// <summary>
    /// Returns the error for the exception, or <see langword="null"/> when the exception is not a connection failure.
    /// </summary>
    public static Error? Find(Exception exception) => exception switch
    {
        // HttpClient reports its own timeout and the cancellation of the caller with the same exception type. Only the
        // timeout has this inner exception.
        OperationCanceledException { InnerException: TimeoutException } => HttpErrors.Timeout,
        HttpRequestException => HttpErrors.Unavailable,
        _ when IsNamed(exception, PollyTimeout) => HttpErrors.Timeout,
        _ when IsNamed(exception, PollyRejection) => HttpErrors.Unavailable,
        _ => null,
    };

    private static bool IsNamed(Exception exception, string typeName)
    {
        for (var type = exception.GetType(); type is not null; type = type.BaseType)
        {
            if (type.FullName == typeName)
            {
                return true;
            }
        }

        return false;
    }
}
