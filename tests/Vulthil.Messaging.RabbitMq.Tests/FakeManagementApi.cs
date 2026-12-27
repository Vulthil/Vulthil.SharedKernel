using System.Net;
using System.Text;

namespace Vulthil.Messaging.RabbitMq.Tests;

/// <summary>
/// Stands in for the RabbitMQ management HTTP API: answers each method and escaped path with the configured status
/// and JSON body (a <c>404</c> for anything not configured), and records every request it gets.
/// </summary>
internal sealed class FakeManagementApi : HttpMessageHandler
{
    private readonly Dictionary<(HttpMethod Method, string Path), Queue<(HttpStatusCode Status, string Body)>> _responses = [];
    private readonly List<RecordedRequest> _requests = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>
    /// Answers the request with <paramref name="body"/>. Several answers for the same request are given in turn, and the
    /// last one repeats.
    /// </summary>
    public FakeManagementApi Respond(HttpMethod method, string path, string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        lock (_gate)
        {
            if (!_responses.TryGetValue((method, path), out var answers))
            {
                answers = new Queue<(HttpStatusCode, string)>();
                _responses[(method, path)] = answers;
            }

            answers.Enqueue((status, body));
        }

        return this;
    }

    /// <summary>
    /// Answers the request with <paramref name="body"/> from now on, instead of the answers that were configured before.
    /// </summary>
    public void Replace(HttpMethod method, string path, string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        lock (_gate)
        {
            _responses[(method, path)] = new Queue<(HttpStatusCode, string)>([(status, body)]);
        }
    }

    public int Count(HttpMethod method, string path) => Requests.Count(request => request.Method == method && request.Path == path);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        (HttpStatusCode Status, string Body) answer = (HttpStatusCode.NotFound, string.Empty);

        lock (_gate)
        {
            _requests.Add(new RecordedRequest(request.Method, path, request.Headers.Authorization?.ToString()));
            if (_responses.TryGetValue((request.Method, path), out var answers) && answers.Count > 0)
            {
                answer = answers.Count > 1 ? answers.Dequeue() : answers.Peek();
            }
        }

        return Task.FromResult(new HttpResponseMessage(answer.Status)
        {
            Content = new StringContent(answer.Body, Encoding.UTF8, "application/json"),
        });
    }

    public sealed record RecordedRequest(HttpMethod Method, string Path, string? Authorization);
}
