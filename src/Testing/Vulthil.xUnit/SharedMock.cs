using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vulthil.Extensions.Testing;

namespace Vulthil.xUnit;

/// <summary>
/// A mock that a factory registers one time and that every test host of the factory uses, so a test can set it up
/// without a host of its own. A reset brings it back to its default setups.
/// </summary>
internal sealed class SharedMock : IResettableTestState
{
    private readonly Action _applyDefaults;

    /// <summary>
    /// Initializes a shared mock and applies its default setups.
    /// </summary>
    /// <param name="serviceType">The service that the mock replaces.</param>
    /// <param name="mock">The mock.</param>
    /// <param name="applyDefaults">Applies the default setups to <paramref name="mock"/>.</param>
    public SharedMock(Type serviceType, Mock mock, Action applyDefaults)
    {
        ServiceType = serviceType;
        Mock = mock;
        _applyDefaults = applyDefaults;
        applyDefaults();
    }

    public Type ServiceType { get; }

    public Mock Mock { get; }

    /// <summary>
    /// Replaces every registration of the service with the mock.
    /// </summary>
    /// <param name="services">The services of a test host.</param>
    public void ReplaceIn(IServiceCollection services)
    {
        services.RemoveAll(ServiceType);
        services.AddSingleton(ServiceType, Mock.Object);
    }

    public ValueTask ResetAsync(CancellationToken cancellationToken = default)
    {
        Mock.Reset();

        // Moq keeps these two options in a reset, so a test that changes one would change it for the next test too.
        Mock.CallBase = false;
        Mock.DefaultValueProvider = DefaultValueProvider.Empty;

        _applyDefaults();
        return ValueTask.CompletedTask;
    }
}
