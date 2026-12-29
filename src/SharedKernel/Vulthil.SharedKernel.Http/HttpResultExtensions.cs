using System.Net;
using System.Text.Json;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Http;

/// <summary>
/// Turns the answer of a <c>Vulthil.SharedKernel.Api</c> service back into a <see cref="Result"/> or an
/// <see cref="Outcome{TValue, TError}"/>. Call a method directly on the task of the request:
/// <c>httpClient.GetAsync("orders/1").ToResultAsync&lt;Order&gt;(cancellationToken)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Every method waits for the answer, reads it and disposes it. A failed answer gives the error that the service answered
/// with (see <see cref="HttpErrors.FromResponse"/>). A service that cannot be reached, an answer that comes too late and a
/// body that cannot be read also give an error, with one of the codes of <see cref="HttpErrors"/>. This includes the
/// timeouts and the open circuits of the .NET resilience handler.
/// </para>
/// <para>
/// A call that the caller cancels throws an <see cref="OperationCanceledException"/>. Every other exception, such as the
/// one for a request without an address, is a mistake in the calling code and is not caught.
/// </para>
/// </remarks>
public static class HttpResultExtensions
{
    /// <summary>
    /// Turns the answer into a <see cref="Result"/>. The body of a successful answer is not read.
    /// </summary>
    /// <param name="responseTask">The task of the request.</param>
    /// <param name="cancellationToken">A token to cancel the reading of the answer.</param>
    /// <returns>A success for a successful status code, otherwise a failure.</returns>
    public static async Task<Result> ToResultAsync(this Task<HttpResponseMessage> responseTask, CancellationToken cancellationToken)
    {
        var answer = await ReadAsync<Success>(responseTask, readValue: null, cancellationToken).ConfigureAwait(false);

        return answer.Problem is { } problem ? Result.Failure(problem.Error) : Result.Success();
    }

    /// <inheritdoc cref="ToResultAsync{TValue}(Task{HttpResponseMessage}, JsonSerializerOptions, CancellationToken)"/>
    public static Task<Result<TValue>> ToResultAsync<TValue>(this Task<HttpResponseMessage> responseTask, CancellationToken cancellationToken)
        where TValue : notnull =>
        responseTask.ToResultAsync<TValue>(JsonSerializerOptions.Web, cancellationToken);

    /// <summary>
    /// Turns the answer into a <see cref="Result{TValue}"/>.
    /// </summary>
    /// <typeparam name="TValue">The type of the JSON body of a successful answer.</typeparam>
    /// <param name="responseTask">The task of the request.</param>
    /// <param name="options">The options to read the value with. Without them, the method uses
    /// <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A token to cancel the reading of the answer.</param>
    /// <returns>A success with the value for a successful status code, otherwise a failure.</returns>
    public static async Task<Result<TValue>> ToResultAsync<TValue>(this Task<HttpResponseMessage> responseTask, JsonSerializerOptions options, CancellationToken cancellationToken)
        where TValue : notnull
    {
        ArgumentNullException.ThrowIfNull(options);

        var answer = await ReadAsync(responseTask, stream => JsonSerializer.DeserializeAsync<TValue>(stream, options, cancellationToken), cancellationToken).ConfigureAwait(false);

        return answer.Problem is { } problem ? Result.Failure<TValue>(problem.Error) : Result.Success(answer.Value!);
    }

    /// <inheritdoc cref="ToOutcomeAsync{TError}(Task{HttpResponseMessage}, Func{Error, TError}, JsonSerializerOptions, CancellationToken)"/>
    public static Task<Outcome<Success, TError>> ToOutcomeAsync<TError>(
        this Task<HttpResponseMessage> responseTask,
        Func<Error, TError> onUnlistedError,
        CancellationToken cancellationToken)
        where TError : notnull =>
        responseTask.ToOutcomeAsync(onUnlistedError, JsonSerializerOptions.Web, cancellationToken);

    /// <summary>
    /// Turns the answer into an <see cref="Outcome{TValue, TError}"/> without a value. The body of a successful answer is
    /// not read.
    /// </summary>
    /// <inheritdoc cref="ToOutcomeAsync{TValue, TError}(Task{HttpResponseMessage}, Func{Error, TError}, JsonSerializerOptions, CancellationToken)" path="/remarks"/>
    /// <typeparam name="TError">The type that lists the errors of the operation.</typeparam>
    /// <param name="responseTask">The task of the request.</param>
    /// <param name="onUnlistedError">Chooses the error for a failure that is neither a <see cref="ValidationError"/> nor one
    /// of the public records of <typeparamref name="TError"/>.</param>
    /// <param name="options">The options to read the error record with. Without them, the method uses
    /// <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A token to cancel the reading of the answer.</param>
    /// <returns>A success for a successful status code, otherwise a failure.</returns>
    public static async Task<Outcome<Success, TError>> ToOutcomeAsync<TError>(
        this Task<HttpResponseMessage> responseTask,
        Func<Error, TError> onUnlistedError,
        JsonSerializerOptions options,
        CancellationToken cancellationToken)
        where TError : notnull
    {
        ArgumentNullException.ThrowIfNull(onUnlistedError);
        ArgumentNullException.ThrowIfNull(options);

        var answer = await ReadAsync<Success>(responseTask, readValue: null, cancellationToken).ConfigureAwait(false);

        return ToOutcome(answer, onUnlistedError, options);
    }

    /// <inheritdoc cref="ToOutcomeAsync{TValue, TError}(Task{HttpResponseMessage}, Func{Error, TError}, JsonSerializerOptions, CancellationToken)"/>
    public static Task<Outcome<TValue, TError>> ToOutcomeAsync<TValue, TError>(
        this Task<HttpResponseMessage> responseTask,
        Func<Error, TError> onUnlistedError,
        CancellationToken cancellationToken)
        where TValue : notnull
        where TError : notnull =>
        responseTask.ToOutcomeAsync<TValue, TError>(onUnlistedError, JsonSerializerOptions.Web, cancellationToken);

    /// <summary>
    /// Turns the answer into an <see cref="Outcome{TValue, TError}"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An error record that <typeparamref name="TError"/> lists comes back as the same record, with its own properties,
    /// when it has a <see cref="PublicErrorAttribute"/> on both sides. The service and the client can share the record, or
    /// the client can declare a record with the same name and the same properties. A <see cref="ValidationError"/> comes
    /// back as a <see cref="ValidationError"/>.
    /// </para>
    /// <para>
    /// For every other failure, such as a service that cannot be reached, <paramref name="onUnlistedError"/> chooses the
    /// error.
    /// </para>
    /// </remarks>
    /// <typeparam name="TValue">The type of the JSON body of a successful answer.</typeparam>
    /// <typeparam name="TError">The type that lists the errors of the operation.</typeparam>
    /// <param name="responseTask">The task of the request.</param>
    /// <param name="onUnlistedError">Chooses the error for a failure that is neither a <see cref="ValidationError"/> nor one
    /// of the public records of <typeparamref name="TError"/>.</param>
    /// <param name="options">The options to read the value and the error record with. Without them, the
    /// method uses <see cref="JsonSerializerOptions.Web"/>.</param>
    /// <param name="cancellationToken">A token to cancel the reading of the answer.</param>
    /// <returns>A success with the value for a successful status code, otherwise a failure.</returns>
    public static async Task<Outcome<TValue, TError>> ToOutcomeAsync<TValue, TError>(
        this Task<HttpResponseMessage> responseTask,
        Func<Error, TError> onUnlistedError,
        JsonSerializerOptions options,
        CancellationToken cancellationToken)
        where TValue : notnull
        where TError : notnull
    {
        ArgumentNullException.ThrowIfNull(onUnlistedError);
        ArgumentNullException.ThrowIfNull(options);

        var answer = await ReadAsync(responseTask, stream => JsonSerializer.DeserializeAsync<TValue>(stream, options, cancellationToken), cancellationToken).ConfigureAwait(false);

        return ToOutcome(answer, onUnlistedError, options);
    }

    private static Outcome<TValue, TError> ToOutcome<TValue, TError>(Answer<TValue> answer, Func<Error, TError> onUnlistedError, JsonSerializerOptions options)
        where TValue : notnull
        where TError : notnull
    {
        if (answer.Problem is not { } problem)
        {
            return new Outcome<TValue, TError>(answer.Value!);
        }

        if (ErrorRecordReader<TError>.TryRead(problem, options, out var error))
        {
            return new Outcome<TValue, TError>(error);
        }

        return problem.Error is ValidationError validationError
            ? new Outcome<TValue, TError>(validationError)
            : new Outcome<TValue, TError>(onUnlistedError(problem.Error));
    }

    private static async Task<Answer<TValue>> ReadAsync<TValue>(
        Task<HttpResponseMessage> responseTask,
        Func<Stream, ValueTask<TValue?>>? readValue,
        CancellationToken cancellationToken)
        where TValue : notnull
    {
        ArgumentNullException.ThrowIfNull(responseTask);

        try
        {
            using var response = await responseTask.ConfigureAwait(false);
            if (response.IsSuccessStatusCode && readValue is null)
            {
                return new Answer<TValue>(default, Problem: null);
            }

            // The whole body is loaded first, so a connection that breaks fails here and not inside the JSON reader.
            await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                return response.IsSuccessStatusCode
                    ? await ReadValueAsync(body, readValue!).ConfigureAwait(false)
                    : new Answer<TValue>(default, await ReadProblemAsync(response.StatusCode, body, cancellationToken).ConfigureAwait(false));
            }
        }
        catch (Exception exception) when (ConnectionFailures.Find(exception) is { } error)
        {
            return Failed<TValue>(error);
        }
    }

    private static async Task<Answer<TValue>> ReadValueAsync<TValue>(Stream body, Func<Stream, ValueTask<TValue?>> readValue)
        where TValue : notnull
    {
        if (body.Length == 0)
        {
            return Failed<TValue>(HttpErrors.EmptyBody);
        }

        try
        {
            return await readValue(body).ConfigureAwait(false) is { } value
                ? new Answer<TValue>(value, Problem: null)
                : Failed<TValue>(HttpErrors.EmptyBody);
        }
        catch (JsonException)
        {
            return Failed<TValue>(HttpErrors.InvalidBody);
        }
    }

    private static async Task<Problem> ReadProblemAsync(HttpStatusCode statusCode, Stream body, CancellationToken cancellationToken)
    {
        try
        {
            var problem = await JsonSerializer.DeserializeAsync<JsonElement>(body, JsonSerializerOptions.Web, cancellationToken).ConfigureAwait(false);

            return Problem.Read(statusCode, problem);
        }
        catch (JsonException)
        {
            return Problem.Read(statusCode, body: null);
        }
    }

    private static Answer<TValue> Failed<TValue>(Error error)
        where TValue : notnull =>
        new(default, new Problem(error, ErrorData: null));

    /// <summary>
    /// The answer to a request: a problem, or the value when there is none.
    /// </summary>
    private readonly record struct Answer<TValue>(TValue? Value, Problem? Problem)
        where TValue : notnull;
}
