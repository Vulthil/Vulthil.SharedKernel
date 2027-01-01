using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Extensions.Hosting;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.xUnit.Tests;

public sealed class SharedMockTests : BaseUnitTestCase
{
    private const string DefaultAnswer = "default";
    private const string TestAnswer = "test";

    private readonly EmptyContainerHost _containerHost = new();
    private readonly SharedMockFactory _factory;

    public SharedMockTests() => _factory = new SharedMockFactory(_containerHost);

    protected override async ValueTask DisposeAsyncCore()
    {
        await _factory.DisposeAsync();
        await _containerHost.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task TheTestsOfAClassWithASharedMockRunOnOneHost()
    {
        // Arrange
        _factory.Add<IMailer>();
        string[] recipients = ["first", "second", "third"];

        // Act
        foreach (var recipient in recipients)
        {
            await using var test = new IntegrationTest(_factory);
            test.Shared<IMailer>().Setup(mailer => mailer.Send(recipient)).Returns(TestAnswer);
            test.AppMailer.Send(recipient).ShouldBe(TestAnswer);
            test.Shared<IMailer>().Verify(mailer => mailer.Send(It.IsAny<string>()), Times.Once);
        }

        // Assert
        _factory.BuiltHosts.ShouldBe(1);
    }

    [Fact]
    public async Task TheMockReplacesEveryRegistrationOfTheService()
    {
        // Arrange
        _factory.Add<IMailer>();
        _factory.AppServices = services => services
            .AddSingleton<IMailer, RealMailer>()
            .AddScoped<IMailer, RealMailer>()
            .AddTransient<IMailer>(_ => new RealMailer());
        await using var test = new IntegrationTest(_factory);

        // Act
        var mailers = test.AppServices.GetServices<IMailer>();

        // Assert
        mailers.ShouldHaveSingleItem().ShouldBeSameAs(_factory.GetSharedMock<IMailer>().Object);
    }

    [Theory]
    [InlineData(TestDouble.Instance)]
    [InlineData(TestDouble.Mock)]
    [InlineData(TestDouble.Real)]
    public async Task ADoubleOfTheTestReplacesTheSharedMockInTheHostOfThatTestOnly(TestDouble kind)
    {
        // Arrange
        _factory.Add<IMailer>();
        var sharedMailer = _factory.GetSharedMock<IMailer>().Object;
        await using var testWithDouble = new IntegrationTest(_factory);
        testWithDouble.Register(kind);

        // Act
        var mailerOfTheTest = testWithDouble.AppMailer;
        var mailerOfTheSharedHost = _factory.Services.GetRequiredService<IMailer>();

        // Assert
        mailerOfTheTest.ShouldNotBeSameAs(sharedMailer);
        mailerOfTheSharedHost.ShouldBeSameAs(sharedMailer);
    }

    [Fact]
    public async Task TheHostOfOneTestUsesTheSameSharedMock()
    {
        // Arrange
        _factory.Add<IMailer>();
        _ = _factory.Services;
        await using var test = new IntegrationTest(_factory);
        test.RegisterClock();
        test.Shared<IMailer>().Setup(mailer => mailer.Send("someone")).Returns(TestAnswer);

        // Act
        var answer = test.AppMailer.Send("someone");

        // Assert
        answer.ShouldBe(TestAnswer);
        _factory.BuiltHosts.ShouldBe(2);
    }

    [Fact]
    public async Task AfterATestTheMockHasOnlyItsDefaultSetups()
    {
        // Arrange
        _factory.Add<IMailer>(mock => mock.Setup(mailer => mailer.Send(It.IsAny<string>())).Returns(DefaultAnswer));
        await using (var firstTest = new IntegrationTest(_factory))
        {
            var mock = firstTest.Shared<IMailer>();
            mock.Setup(mailer => mailer.Send(It.IsAny<string>())).Returns(TestAnswer);
            mock.SetupGet(mailer => mailer.Name).Returns(TestAnswer);
            mock.CallBase = true;
            mock.DefaultValue = DefaultValue.Mock;
            firstTest.AppMailer.Send("someone").ShouldBe(TestAnswer);
        }

        await using var nextTest = new IntegrationTest(_factory);
        var nextMock = nextTest.Shared<IMailer>();
        var recordedCalls = nextMock.Invocations.Count;

        // Act
        var answer = nextTest.AppMailer.Send("someone");

        // Assert
        answer.ShouldBe(DefaultAnswer);
        recordedCalls.ShouldBe(0);
        nextMock.Object.Name.ShouldBeNull();
        nextMock.CallBase.ShouldBeFalse();
        nextMock.DefaultValue.ShouldBe(DefaultValue.Empty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATestThatNeverUsesTheHostLeavesNoSetupForTheNextTest(bool sharedHostRuns)
    {
        // Arrange
        _factory.Add<IMailer>();
        if (sharedHostRuns)
        {
            _ = _factory.Services;
        }

        await using (var testWithoutHost = new IntegrationTest(_factory))
        {
            testWithoutHost.Shared<IMailer>().Setup(mailer => mailer.Send("someone")).Returns(TestAnswer);
        }

        await using var nextTest = new IntegrationTest(_factory);

        // Act
        var answer = nextTest.AppMailer.Send("someone");

        // Assert
        answer.ShouldBeNull();
    }

    [Fact]
    public async Task ACallFromTheEndOfTheScopeOfATestIsNotRecordedForTheNextTest()
    {
        // Arrange
        _factory.Add<IMailer>();
        _factory.AppServices = services => services.AddScoped<MailerThatSaysGoodbye>();
        await using (var firstTest = new IntegrationTest(_factory))
        {
            _ = firstTest.AppServices.GetRequiredService<MailerThatSaysGoodbye>();
        }

        // Act
        var recordedCalls = _factory.GetSharedMock<IMailer>().Invocations;

        // Assert
        recordedCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheMockIsResetWhileTheBackgroundServicesArePaused()
    {
        // Arrange
        var log = new ConcurrentQueue<string>();
        _factory.Add<IMailer>(_ => log.Enqueue("defaults"));
        _factory.AppServices = services => services.AddSingleton<IHostedService>(new Worker(log));

        // Act
        await using (var test = new IntegrationTest(_factory))
        {
            _ = test.AppMailer;
        }

        // Assert
        log.ShouldBe(["defaults", "start", "stop", "defaults", "start"]);
    }

    [Fact]
    public async Task AFailureOfTheDefaultSetupsInAResetNamesTheService()
    {
        // Arrange
        var isRegistered = false;
        _factory.Add<IMailer>(_ =>
        {
            if (isRegistered)
            {
                throw new InvalidOperationException("The setup is broken.");
            }

            isRegistered = true;
        });

        // Act
        var exception = await Should.ThrowAsync<AggregateException>(_factory.ResetAsync);

        // Assert
        exception.InnerExceptions.ShouldHaveSingleItem().Message.ShouldBe("Resetting 'SharedMock<IMailer>' failed.");
    }

    [Fact]
    public void ASecondMockForTheSameServiceIsRejected()
    {
        // Arrange
        _factory.Add<IMailer>();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Add<IMailer>());

        // Assert
        exception.Message.ShouldStartWith("A shared mock for 'IMailer' is already registered.");
    }

    [Fact]
    public async Task ARequestForAServiceWithoutASharedMockSaysHowToRegisterOne()
    {
        // Arrange
        await using var test = new IntegrationTest(_factory);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => test.Shared<IMailer>());

        // Assert
        exception.Message.ShouldStartWith("No shared mock registered for 'IMailer'. Call AddSharedMock<IMailer>() in the constructor of the factory");
    }

    public enum TestDouble
    {
        Instance,
        Mock,
        Real,
    }

    public interface IMailer
    {
        string Name { get; }

        string Send(string recipient);
    }

    public sealed class RealMailer : IMailer
    {
        public string Name => "real";

        public string Send(string recipient) => "real";
    }

    public sealed class MailerThatSaysGoodbye(IMailer mailer) : IDisposable
    {
        public void Dispose() => mailer.Send("goodbye");
    }

    public sealed class EmptyContainerHost : ContainerHost;

    public sealed class SharedMockFactory(ContainerHost containerHost) : BaseWebApplicationFactory<Program>(containerHost)
    {
        public int BuiltHosts { get; private set; }

        public Action<IServiceCollection> AppServices { get; set; } = _ => { };

        public void Add<TService>(Action<Mock<TService>>? configureDefaults = null)
            where TService : class
            => AddSharedMock(configureDefaults);

        protected override void ConfigureCustomWebHost(IWebHostBuilder builder) => builder.ConfigureServices(services => AppServices(services));

        protected override IHost CreateHost(IHostBuilder builder)
        {
            BuiltHosts++;
            return base.CreateHost(builder);
        }
    }

    public sealed class IntegrationTest(SharedMockFactory factory) : BaseIntegrationTestCase<Program>(factory)
    {
        public IServiceProvider AppServices => ScopedServices;

        public IMailer AppMailer => ScopedServices.GetRequiredService<IMailer>();

        public Mock<TService> Shared<TService>()
            where TService : class
            => SharedMock<TService>();

        public void Register(TestDouble kind)
        {
            switch (kind)
            {
                case TestDouble.Instance:
                    Use<IMailer>(new RealMailer());
                    break;
                case TestDouble.Mock:
                    GetMock<IMailer>();
                    break;
                default:
                    UseRealFor<IMailer, RealMailer>();
                    break;
            }
        }

        public void RegisterClock() => Use<TimeProvider>(new FakeTimeProvider());
    }

    public sealed class Worker(ConcurrentQueue<string> log) : IRestartableHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            log.Enqueue("start");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            log.Enqueue("stop");
            return Task.CompletedTask;
        }
    }
}
