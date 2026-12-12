using System;
using System.Threading;

namespace Vulthil.xUnit;

/// <summary>
/// A test resource that performs setup during host startup using the application's services &#8212; for example a
/// Cosmos store creating its database and containers through the registered <c>DbContext</c>. Invoked each time a test
/// host starts, after database migrations and before the application's background services, so the resource is ready
/// before the first test that uses the host runs.
/// </summary>
/// <remarks>
/// Distinct from <see cref="IResettableResource"/>: startup setup runs when a test host starts, whereas a reset runs
/// after each test. A resource may implement both &#8212; creating its store at startup and recreating it between tests.
/// </remarks>
public interface IStartupResource
{
    /// <summary>
    /// Performs the resource's setup for a starting test host.
    /// </summary>
    /// <param name="serviceProvider">The application's root service provider; create a scope from it to resolve scoped services.</param>
    /// <param name="cancellationToken">The host's startup token; cancelled when the host start is cancelled.</param>
    /// <returns>A task representing the asynchronous setup work.</returns>
    ValueTask InitializeAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken = default);
}
