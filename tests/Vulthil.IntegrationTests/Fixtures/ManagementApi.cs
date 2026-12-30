using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Vulthil.IntegrationTests.Fixtures;

/// <summary>
/// Creates clients for the management API of the test broker. The API can answer with a server error for a short time,
/// for example while the broker deletes the queue that a test asks for. A client asks again until it gets another answer.
/// When the caller's wait or the client's timeout ends first, the request fails with the path and the last status code.
/// </summary>
internal static class ManagementApi
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(100);

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The client disposes its handlers.")]
    public static HttpClient CreateClient(Uri managementUri, HttpMessageHandler? innerHandler = null)
    {
        var client = new HttpClient(new ServerErrorRetryHandler(innerHandler ?? new HttpClientHandler())) { BaseAddress = managementUri };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("guest:guest")));
        return client;
    }

    private sealed class ServerErrorRetryHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpStatusCode? serverError = null;
            try
            {
                while (true)
                {
                    var response = await base.SendAsync(request, cancellationToken);
                    if (response.StatusCode < HttpStatusCode.InternalServerError)
                    {
                        return response;
                    }

                    serverError = response.StatusCode;
                    response.Dispose();
                    await Task.Delay(RetryInterval, cancellationToken);
                }
            }
            catch (OperationCanceledException exception) when (serverError is { } status)
            {
                // HttpClient turns an HttpRequestException into a cancellation once the token is canceled, and a poll
                // reports that as a state that was not reached. A TimeoutException gets to the test as it is.
                throw new TimeoutException(
                    $"The management API still answered {request.Method} {request.RequestUri?.AbsolutePath} with {(int)status} ({status}) when the wait ended.",
                    exception);
            }
        }
    }
}
