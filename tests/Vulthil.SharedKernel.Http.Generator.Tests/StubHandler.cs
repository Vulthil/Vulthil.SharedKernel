using System.Net;
using System.Net.Http.Headers;

namespace Vulthil.SharedKernel.Http.Generator.Tests;

/// <summary>
/// Plays the service: it keeps the request and gives one answer.
/// </summary>
internal sealed class StubHandler : HttpMessageHandler
{
    public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

    public string? Body { get; set; }

    public string? Address { get; private set; }

    public HttpRequestHeaders? RequestHeaders { get; private set; }

    public string? RequestBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Address = $"{request.Method} {request.RequestUri!.PathAndQuery}";
        RequestHeaders = request.Headers;
        RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        return new HttpResponseMessage(StatusCode) { Content = Body is null ? null : new StringContent(Body) };
    }
}
