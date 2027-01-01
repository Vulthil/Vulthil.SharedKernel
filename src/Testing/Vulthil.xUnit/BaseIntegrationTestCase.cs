using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vulthil.xUnit.Http;

namespace Vulthil.xUnit;

/// <summary>
/// Base class for integration tests that run against a <see cref="BaseWebApplicationFactory{TEntryPoint}"/> with
/// container-based infrastructure. Builds on <see cref="BaseUnitTestCase"/>, so a test registers doubles the same way
/// a unit test does: any service registered on the test case — <see cref="BaseUnitTestCase.Use{TService}"/>,
/// <see cref="BaseUnitTestCase.GetMock{TMock}"/>, <see cref="BaseUnitTestCase.UseReal{TService}"/> or
/// <see cref="BaseUnitTestCase.UseRealFor{TService, TImplementation}"/> — before the host is first touched replaces
/// that service in a per-test copy of the host, so an external dependency is mocked with one line. A mock that many
/// tests need belongs on the factory: <see cref="SharedMock{TService}"/> needs no copy of the host.
/// </summary>
/// <remarks>
/// Supply the factory as an <see cref="IClassFixture{TFixture}"/> (or collection fixture) so its containers are
/// started once and shared across the tests in that scope; database state, and every
/// <see cref="Vulthil.Extensions.Testing.IResettableTestState"/> registered in the hosts (such as the messaging test
/// harness), is reset after each test. Tests that register no services share the fixture's test host; a test that
/// registers services runs on a derived host built through
/// <see cref="WebApplicationFactory{TEntryPoint}.WithWebHostBuilder"/>, disposed after the test. Both hosts use the
/// fixture's databases and virtual hosts, so while the derived host runs, the shared host pauses its restartable hosted
/// services (see <see cref="BaseWebApplicationFactory{TEntryPoint}"/>). Application logs reach the currently running
/// test through the factory's TestContext-routed logger.
/// </remarks>
/// <typeparam name="TEntryPoint">The application's entry point type, typically <c>Program</c>.</typeparam>
public abstract class BaseIntegrationTestCase<TEntryPoint> : BaseUnitTestCase
    where TEntryPoint : class
{
    private readonly Lazy<WebApplicationFactory<TEntryPoint>> _lazyFactory;
    private readonly Lazy<HttpClient> _client;
    private readonly HashSet<Type> _testCaseServices = [];
    private readonly object _gate = new();
    private AsyncServiceScope? _scope;

    /// <summary>
    /// Initializes a new instance with the shared web application factory and optional test output.
    /// </summary>
    /// <param name="factory">The factory fixture providing the container infrastructure and the test host.</param>
    /// <param name="testOutputHelper">Optional output helper for writing test output directly.</param>
    protected BaseIntegrationTestCase(BaseWebApplicationFactory<TEntryPoint> factory, ITestOutputHelper? testOutputHelper = null)
    {
        ArgumentNullException.ThrowIfNull(factory);

        FactoryFixture = factory;
        TestOutputHelper = testOutputHelper;
        _lazyFactory = new(CreateFactory);

        // Creating the client builds the host, which calls back into this instance (ConfigureTestCaseServices), so it
        // runs without a lock. A client that loses a creation race stays with the factory, which disposes it.
        _client = new(() => Factory.CreateClient(), LazyThreadSafetyMode.PublicationOnly);
    }

    /// <summary>
    /// Gets the shared factory fixture providing the container infrastructure and the test host.
    /// </summary>
    protected BaseWebApplicationFactory<TEntryPoint> FactoryFixture { get; }

    /// <summary>
    /// Gets the web application factory this test runs against, created on first access via <see cref="CreateFactory"/>.
    /// </summary>
    protected WebApplicationFactory<TEntryPoint> Factory => _lazyFactory.Value;

    /// <summary>
    /// Gets the test output helper passed to the constructor, or <see langword="null"/> if not provided. Application
    /// logs are routed to the running test automatically; the helper is for writing test output directly.
    /// </summary>
    protected ITestOutputHelper? TestOutputHelper { get; }

    /// <summary>
    /// Gets a scoped service provider resolved from the test application's root services.
    /// The scope is created on first access and disposed after each test.
    /// </summary>
    protected IServiceProvider ScopedServices
    {
        get
        {
            // Building the host runs the application's entry point on another thread, which calls back into this
            // instance through ConfigureTestCaseServices; holding _gate across that build would deadlock it.
            var hostServices = Factory.Services;
            lock (_gate)
            {
                _scope ??= hostServices.CreateAsyncScope();

                return _scope.Value.ServiceProvider;
            }
        }
    }

    /// <summary>
    /// Gets an <see cref="HttpClient"/> connected to the test server, created on first access.
    /// </summary>
    protected HttpClient Client => _client.Value;

    /// <summary>
    /// Creates the <see cref="WebApplicationFactory{TEntryPoint}"/> this test runs against. By default this is the
    /// shared <see cref="FactoryFixture"/>, so every test in the class reuses one test host — unless the test
    /// registered services on the test case first, in which case it is a per-test derived factory whose host has
    /// those services swapped in (see <see cref="ConfigureTestCaseServices"/>). Override to derive a per-test factory
    /// yourself (for example <c>FactoryFixture.WithWebHostBuilder(...)</c>) when the tests need other per-test host
    /// configuration; call <see cref="ConfigureTestCaseServices"/> from the builder's <c>ConfigureTestServices</c> to
    /// keep the registered doubles. A derived factory is disposed automatically after each test, and the post-test
    /// reset covers every live host of the fixture without building one.
    /// </summary>
    /// <returns>The factory the current test should run against.</returns>
    protected virtual WebApplicationFactory<TEntryPoint> CreateFactory()
    {
        var serviceTypes = SnapshotTestCaseServices();
        return serviceTypes.Length == 0
            ? FactoryFixture
            : FactoryFixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => ReplaceServices(services, serviceTypes)));
    }

    /// <summary>
    /// Replaces, in <paramref name="services"/>, every service registered on this test case with the instance the
    /// auto-mocker holds for it: the explicit <see cref="BaseUnitTestCase.Use{TService}"/> instance, the mock from
    /// <see cref="BaseUnitTestCase.GetMock{TMock}"/>, or the real instance from
    /// <see cref="BaseUnitTestCase.UseReal{TService}"/>. Register under the service type the application resolves
    /// (<c>Use&lt;IWeatherClient&gt;(stub)</c>, not <c>Use(stub)</c>), since the replacement is keyed by that type.
    /// The default <see cref="CreateFactory"/> applies this for you; an override applies it from its own
    /// <c>ConfigureTestServices</c>.
    /// </summary>
    /// <param name="services">The test host's service collection.</param>
    protected void ConfigureTestCaseServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        ReplaceServices(services, SnapshotTestCaseServices());
    }

    private void ReplaceServices(IServiceCollection services, Type[] serviceTypes)
    {
        foreach (var serviceType in serviceTypes)
        {
            services.RemoveAll(serviceType);
            services.AddSingleton(serviceType, AutoMocker.Get(serviceType));
        }
    }

    private Type[] SnapshotTestCaseServices()
    {
        lock (_gate)
        {
            return [.. _testCaseServices];
        }
    }

    /// <summary>
    /// Gets the HTTP mock registered for the named HTTP client <paramref name="name"/>, for configuring stubbed
    /// responses and inspecting captured requests. The mock is reset after each test.
    /// </summary>
    /// <param name="name">The logical name of the HTTP client registered via <c>AddHttpMock</c> on the factory.</param>
    /// <returns>The registered HTTP mock.</returns>
    protected IHttpMock HttpMock(string name) => FactoryFixture.GetHttpMock(name);

    /// <summary>
    /// Gets the HTTP mock registered for the typed client <typeparamref name="TClient"/>, for configuring stubbed
    /// responses and inspecting captured requests. The mock is reset after each test.
    /// </summary>
    /// <typeparam name="TClient">The typed client service type registered via <c>AddHttpMock</c> on the factory.</typeparam>
    /// <returns>The registered HTTP mock.</returns>
    protected IHttpMock HttpMock<TClient>()
        where TClient : class
        => FactoryFixture.GetHttpMock<TClient>();

    /// <summary>
    /// Gets the mock that the factory shares between all of its test hosts for <typeparamref name="TService"/>, to set it
    /// up and to verify it. The test needs no host of its own, and it can set up the mock at any time. After the test, the
    /// mock is reset to the default setups of the factory.
    /// </summary>
    /// <remarks>
    /// <see cref="GetMock{TMock}"/> is different: it gives a new mock and puts it in a new host for this test only.
    /// </remarks>
    /// <typeparam name="TService">The service type registered via <c>AddSharedMock</c> on the factory.</typeparam>
    /// <returns>The shared mock, the instance that the application uses.</returns>
    /// <exception cref="InvalidOperationException">The factory has no shared mock for <typeparamref name="TService"/>.</exception>
    protected Mock<TService> SharedMock<TService>()
        where TService : class
        => FactoryFixture.GetSharedMock<TService>();

    /// <inheritdoc />
    /// <remarks>The registration also swaps <typeparamref name="TService"/> into this test's host; see <see cref="ConfigureTestCaseServices"/>.</remarks>
    protected override void Use<TService>(TService service)
    {
        RegisterTestCaseService(typeof(TService));
        base.Use(service);
    }

    /// <inheritdoc />
    /// <remarks>The mock also replaces <typeparamref name="TMock"/> in this test's host; see <see cref="ConfigureTestCaseServices"/>.</remarks>
    protected override Mock<TMock> GetMock<TMock>()
    {
        RegisterTestCaseService(typeof(TMock));
        return base.GetMock<TMock>();
    }

    /// <inheritdoc />
    /// <remarks>The real instance also replaces <typeparamref name="TService"/> in this test's host; see <see cref="ConfigureTestCaseServices"/>.</remarks>
    protected override void UseReal<TService>()
    {
        RegisterTestCaseService(typeof(TService));
        base.UseReal<TService>();
    }

    /// <inheritdoc />
    /// <remarks>The real instance also replaces <typeparamref name="TService"/> in this test's host; see <see cref="ConfigureTestCaseServices"/>.</remarks>
    protected override void UseRealFor<TService, TImplementation>()
    {
        RegisterTestCaseService(typeof(TService));
        base.UseRealFor<TService, TImplementation>();
    }

    // The InitializeAsyncCore hook may have used a service scope; the test itself starts from a fresh one.
    private protected override ValueTask OnInitializedAsync() => ResetScopeAsync();

    /// <summary>
    /// Disposes the scope, resets the fixture's mocks and live hosts (restartable services paused, resettable resources and
    /// test states reset), disposes the client and any per-test derived factory, then disposes everything the auto-mocker
    /// holds. Override (calling the base implementation) for further cleanup.
    /// </summary>
    /// <returns>A task representing the cleanup work.</returns>
    protected override async ValueTask DisposeAsyncCore()
    {
        try
        {
            // A service of the scope can still use the database or call a mock when it is disposed, so the scope ends
            // before the reset.
            await ResetScopeAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                // A test that never touched Factory changed nothing in a host, but it can have set up a mock of the factory.
                if (_lazyFactory.IsValueCreated || FactoryFixture.HasMocks)
                {
                    await FactoryFixture.ResetAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await DisposeHostAccessAsync().ConfigureAwait(false);
                await base.DisposeAsyncCore().ConfigureAwait(false);
            }
        }
    }

    private async ValueTask DisposeHostAccessAsync()
    {
        if (_client.IsValueCreated)
        {
            _client.Value.Dispose();
        }

        if (_lazyFactory.IsValueCreated && !ReferenceEquals(_lazyFactory.Value, FactoryFixture))
        {
            await _lazyFactory.Value.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Disposes the current service scope, if one exists, so the next access to
    /// <see cref="ScopedServices"/> resolves a fresh scope.
    /// </summary>
    /// <returns>A task representing the asynchronous dispose operation.</returns>
    protected async ValueTask ResetScopeAsync()
    {
        AsyncServiceScope? scope;
        lock (_gate)
        {
            scope = _scope;
            _scope = null;
        }

        if (scope is not null)
        {
            await scope.Value.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void RegisterTestCaseService(Type serviceType)
    {
        lock (_gate)
        {
            // A service registered once the host is built can no longer be swapped in; failing loudly beats a test
            // that silently runs against the real service. Re-registering (or re-fetching a mock) is fine.
            if (_testCaseServices.Add(serviceType) && _lazyFactory.IsValueCreated)
            {
                throw new InvalidOperationException(
                    $"'{serviceType.Name}' was registered after this test's host was built. Register test-case services before first touching Factory, Client or ScopedServices.");
            }
        }
    }
}
