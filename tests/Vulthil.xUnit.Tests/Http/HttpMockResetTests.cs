using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.xUnit.Fixtures;
using Vulthil.xUnit.Http;

namespace Vulthil.xUnit.Tests.Http;

public sealed class HttpMockResetTests : BaseUnitTestCase
{
    private const string ClientName = "probe";

    private static readonly Uri ProbeUri = new("http://probe.test/probe");

    private readonly EmptyContainerHost _containerHost = new();
    private readonly HttpMockFactory _factory;

    public HttpMockResetTests() => _factory = new HttpMockFactory(_containerHost);

    protected override async ValueTask DisposeAsyncCore()
    {
        await _factory.DisposeAsync();
        await _containerHost.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATestThatNeverUsesTheHostLeavesNoResponseForTheNextTest(bool sharedHostRuns)
    {
        // Arrange
        if (sharedHostRuns)
        {
            _ = _factory.Services;
        }

        await using (var testWithoutHost = new IntegrationTest(_factory))
        {
            testWithoutHost.ProbeMock.On(HttpMethod.Get, "/probe").RespondWith(HttpStatusCode.Accepted);
        }

        await using var nextTest = new IntegrationTest(_factory);

        // Act
        using var response = await nextTest.SendProbeAsync();

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.NotImplemented);
    }

    [Fact]
    public async Task ATestWhoseHostDoesNotStartLeavesNoResponseForTheNextTest()
    {
        // Arrange
        await using (var testWithBrokenHost = new IntegrationTest(_factory))
        {
            testWithBrokenHost.ProbeMock.On(HttpMethod.Get, "/probe").RespondWith(HttpStatusCode.Accepted);
            await Should.ThrowAsync<InvalidOperationException>(() => testWithBrokenHost.SendProbeAsync(services => throw new InvalidOperationException("The host does not start.")));
        }

        await using var nextTest = new IntegrationTest(_factory);

        // Act
        using var response = await nextTest.SendProbeAsync();

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.NotImplemented);
    }

    public sealed class EmptyContainerHost : ContainerHost;

    public sealed class HttpMockFactory : BaseWebApplicationFactory<Program>
    {
        public HttpMockFactory(ContainerHost containerHost) : base(containerHost) => AddHttpMock(ClientName);

        public Action<IServiceCollection> AppServices { get; set; } = _ => { };

        protected override void ConfigureCustomWebHost(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            services.AddHttpClient(ClientName);
            AppServices(services);
        });
    }

    public sealed class IntegrationTest(HttpMockFactory factory) : BaseIntegrationTestCase<Program>(factory)
    {
        public IHttpMock ProbeMock => HttpMock(ClientName);

        public async Task<HttpResponseMessage> SendProbeAsync(Action<IServiceCollection>? appServices = null)
        {
            factory.AppServices = appServices ?? (_ => { });
            using var client = Factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);
            return await client.GetAsync(ProbeUri, CancellationToken);
        }
    }
}
