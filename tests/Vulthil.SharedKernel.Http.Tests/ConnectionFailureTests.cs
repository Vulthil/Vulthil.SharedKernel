using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Http.Tests;

/// <summary>
/// Pins what the caller gets when there is no usable answer: a failed result, and an exception only for a cancelled call
/// and for a mistake in the calling code.
/// </summary>
public sealed class ConnectionFailureTests : BaseUnitTestCase
{
    [Fact]
    public async Task AServiceThatCannotBeReachedIsAFailureWithoutTheAddress()
    {
        // Arrange
        using var client = CreateClient(static (_, _) => throw new HttpRequestException("refused (internal-host:5001)"));

        // Act
        var result = await Get(client).ToResultAsync<string>(CancellationToken);

        // Assert
        result.Error.ShouldBe(Error.Failure(HttpErrors.UnavailableCode, "The service could not be reached."));
    }

    [Fact]
    public async Task AConnectionThatBreaksInTheBodyIsAFailure()
    {
        // Arrange
        using var client = CreateClient(static (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) }));

        // Act
        var result = await client.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead, CancellationToken).ToResultAsync<string>(CancellationToken);

        // Assert
        result.Error.Code.ShouldBe(HttpErrors.UnavailableCode);
    }

    [Fact]
    public async Task TheTimeoutOfTheClientIsAFailure()
    {
        // Arrange
        using var client = CreateClient(NeverAnswerAsync);
        client.Timeout = TimeSpan.FromMilliseconds(50);

        // Act
        var result = await Get(client).ToResultAsync(CancellationToken);

        // Assert
        result.Error.ShouldBe(Error.Failure(HttpErrors.TimeoutCode, "The service did not answer in time."));
    }

    [Fact]
    public async Task ACallThatTheCallerCancelsThrows()
    {
        // Arrange
        using var client = CreateClient(NeverAnswerAsync);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        var call = client.GetAsync(Address, source.Token).ToResultAsync(CancellationToken.None);

        // Act
        await source.CancelAsync();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task ARequestWithoutAnAddressThrows()
    {
        // Arrange
        using var client = CreateClient(NeverAnswerAsync);

        // Act
        var call = () => client.GetAsync(new Uri("/orders", UriKind.Relative), CancellationToken).ToResultAsync(CancellationToken);

        // Assert
        await Should.ThrowAsync<InvalidOperationException>(call);
    }

    [Fact]
    public async Task TheTimeoutOfTheResilienceHandlerIsAFailure()
    {
        // Arrange
        await using var provider = CreateResilientClient(static pipeline => pipeline.AddTimeout(TimeSpan.FromMilliseconds(50)), NeverAnswerAsync);
        using var client = provider.GetRequiredService<HttpClient>();

        // Act
        var result = await Get(client).ToResultAsync(CancellationToken);

        // Assert
        await Should.ThrowAsync<TimeoutRejectedException>(() => Get(client));
        result.Error.Code.ShouldBe(HttpErrors.TimeoutCode);
    }

    [Fact]
    public async Task AnOpenCircuitIsAFailure()
    {
        // Arrange
        var circuit = new CircuitBreakerManualControl(isIsolated: true);
        await using var provider = CreateResilientClient(
            pipeline => pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions { ManualControl = circuit }),
            NeverAnswerAsync);
        using var client = provider.GetRequiredService<HttpClient>();

        // Act
        var result = await Get(client).ToResultAsync(CancellationToken);

        // Assert
        await Should.ThrowAsync<BrokenCircuitException>(() => Get(client));
        result.Error.Code.ShouldBe(HttpErrors.UnavailableCode);
    }

    [Fact]
    public async Task ABodyThatIsNotTheExpectedJsonIsAFailure()
    {
        // Arrange
        using var client = CreateClient(static (_, _) => Task.FromResult(Answer(HttpStatusCode.OK, "<html>")));

        // Act
        var result = await Get(client).ToResultAsync<int>(CancellationToken);

        // Assert
        result.Error.Code.ShouldBe(HttpErrors.InvalidBodyCode);
    }

    [Fact]
    public async Task AnOutcomeGivesAConnectionFailureToTheCaller()
    {
        // Arrange
        using var client = CreateClient(static (_, _) => throw new HttpRequestException("refused"));

        // Act
        var outcome = await Get(client).ToOutcomeAsync<int, Error>(static error => error, CancellationToken);

        // Assert
        outcome.Error.Code.ShouldBe(HttpErrors.UnavailableCode);
    }

    [Fact]
    public async Task TheAnswerIsDisposed()
    {
        // Arrange
        using var content = new TrackedContent();
        using var client = CreateClient((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));

        // Act
        await Get(client).ToResultAsync(CancellationToken);

        // Assert
        content.IsDisposed.ShouldBeTrue();
    }

    private static Uri Address { get; } = new("https://service.test/orders");

    private static Task<HttpResponseMessage> Get(HttpClient client) => client.GetAsync(Address, CancellationToken);

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The client disposes its handler.")]
    private static HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) => new(new StubHandler(answer));

    private static ServiceProvider CreateResilientClient(
        Action<ResiliencePipelineBuilder<HttpResponseMessage>> configure,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        var services = new ServiceCollection();
        services.AddHttpClient("resilient")
            .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(answer))
            .AddResilienceHandler("test", configure);
        services.AddTransient(static provider => provider.GetRequiredService<IHttpClientFactory>().CreateClient("resilient"));

        return services.BuildServiceProvider();
    }

    private static HttpResponseMessage Answer(HttpStatusCode statusCode, string body) =>
        new(statusCode) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    private static async Task<HttpResponseMessage> NeverAnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);

        return new HttpResponseMessage();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request, cancellationToken);
    }

    private sealed class TrackedContent() : StringContent("{}")
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("The connection broke."));
    }
}
