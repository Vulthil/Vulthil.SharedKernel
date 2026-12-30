using System.Net;
using Vulthil.Extensions.Testing;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.xUnit;

namespace Vulthil.IntegrationTests;

public sealed class ManagementApiTests : BaseUnitTestCase
{
    private static readonly Uri BrokerUri = new("http://broker.test:15672/");
    private static readonly Uri QueuePath = new("api/queues/shop/orders", UriKind.Relative);
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task ARequestIsSentAgainAfterAServerError()
    {
        // Arrange
        using var broker = new FakeBroker(request => request == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        using var client = ManagementApi.CreateClient(BrokerUri, broker);

        // Act
        using var response = await client.GetAsync(QueuePath, CancellationToken);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        broker.Requests.ShouldBe(2);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task AClientErrorIsReturnedAtOnce(HttpStatusCode clientError)
    {
        // Arrange
        using var broker = new FakeBroker(_ => clientError);
        using var client = ManagementApi.CreateClient(BrokerUri, broker);

        // Act
        using var response = await client.GetAsync(QueuePath, CancellationToken);

        // Assert
        response.StatusCode.ShouldBe(clientError);
        broker.Requests.ShouldBe(1);
    }

    [Fact]
    public async Task AWaitThatEndsDuringServerErrorsFailsWithThePathAndTheLastStatusCode()
    {
        // Arrange
        var timeProvider = new FakeTimeProvider();
        using var broker = new FakeBroker(request =>
        {
            timeProvider.Advance(Patience / 2);
            return request == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.ServiceUnavailable;
        });
        using var client = ManagementApi.CreateClient(BrokerUri, broker);

        // Act
        var wait = Polling.WaitAsync(
            new PollingOptions(Patience) { TimeProvider = timeProvider },
            async cancellationToken =>
            {
                using var response = await client.GetAsync(QueuePath, cancellationToken);
                return response.IsSuccessStatusCode;
            },
            CancellationToken);

        // Assert
        var exception = await Should.ThrowAsync<TimeoutException>(() => wait);
        exception.Message.ShouldContain("GET /api/queues/shop/orders with 503");
    }

    private sealed class FakeBroker(Func<int, HttpStatusCode> answer) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(answer(++Requests)));
    }
}
