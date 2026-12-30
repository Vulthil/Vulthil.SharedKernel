using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Vulthil.xUnit.Tests;

public sealed class HostTrackingBuilderTests : BaseUnitTestCase
{
    private readonly RecordingService _service = new();
    private readonly HostTrackingBuilder _target;

    public HostTrackingBuilderTests() =>
        _target = new HostTrackingBuilder(new HostBuilder().ConfigureServices(services => services.AddSingleton<IHostedService>(_ => _service)));

    protected override ValueTask DisposeAsyncCore()
    {
        _service.Dispose();
        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task TheApplicationCannotDisposeItsHostBeforeTheStartIsAwaited()
    {
        // Arrange
        var hostToStart = _target.Build();
        var applicationHost = hostToStart.Services.GetRequiredService<IHost>().ShouldBeAssignableTo<IAsyncDisposable>();

        // Act
        var disposal = applicationHost.DisposeAsync().AsTask();
        var disposedBeforeTheStart = disposal.IsCompleted;
        await hostToStart.StartAsync(CancellationToken);
        await disposal;

        // Assert
        disposedBeforeTheStart.ShouldBeFalse();
        _service.StartCount.ShouldBe(1);
        _service.IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public void AHostThatWasNeverStartedCanBeDisposed()
    {
        // Arrange
        _ = _target.Build().Services.GetServices<IHostedService>();

        // Act
        _target.DisposeFailedHost();

        // Assert
        _service.IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task AStartThatWorksAfterAFailedOneIsNoFailure()
    {
        // Arrange
        _service.FailuresLeft = 1;
        var hostToStart = _target.Build();
        await Should.ThrowAsync<InvalidOperationException>(() => hostToStart.StartAsync(CancellationToken));

        // Act
        await hostToStart.StartAsync(CancellationToken);
        using var host = _target.GetStartedHost();

        // Assert
        host.Services.ShouldBeSameAs(hostToStart.Services);
        _service.StartCount.ShouldBe(2);
    }

    private sealed class RecordingService : IHostedService, IDisposable
    {
        public int FailuresLeft { get; set; }

        public int StartCount { get; private set; }

        public bool IsDisposed { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            StartCount++;
            return FailuresLeft-- > 0 ? throw new InvalidOperationException("The service does not start.") : Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose() => IsDisposed = true;
    }
}
