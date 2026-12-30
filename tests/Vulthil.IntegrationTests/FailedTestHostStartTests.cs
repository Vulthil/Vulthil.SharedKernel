using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.xUnit;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Covers a derived host that fails to start: an application with minimal hosting disposes such a host itself, before
/// the start failure reaches the test. The class's shared host runs again, and the reset after the test works.
/// </summary>
public sealed class FailedTestHostStartTests(RestartProbeWebApplicationFactory factory)
    : BaseIntegrationTestCase<Program>(factory), IClassFixture<RestartProbeWebApplicationFactory>
{
    private bool _disposedOnce;

    private RestartProbeWebApplicationFactory ProbeFactory => (RestartProbeWebApplicationFactory)FactoryFixture;

    protected override WebApplicationFactory<Program> CreateFactory() =>
        FactoryFixture.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddHostedService<FailingService>()));

    [Fact]
    public async Task TheSharedHostResumesAndIsResetAfterATestHostThatFailedToStart()
    {
        // Arrange
        _ = FactoryFixture.Services;

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => Factory.Services);
        var afterTheFailure = ProbeFactory.Events.ToArray();
        await DisposeAsync();

        // Assert
        exception.Message.ShouldBe(FailingService.Failure);
        afterTheFailure.ShouldBe(["start:host1", "stop:host1", "start:host2", "stop:host2", "start:host1"]);
        ProbeFactory.Events.Skip(afterTheFailure.Length).ShouldBe(["stop:host1", "start:host1"]);
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        if (_disposedOnce)
        {
            return;
        }

        _disposedOnce = true;
        await base.DisposeAsyncCore();
    }

    private sealed class FailingService : IHostedService
    {
        public const string Failure = "The service does not start.";

        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException(Failure);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
