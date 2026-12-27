using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Vulthil.TestHost;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests.Fixtures;

internal sealed class LavinMqTestContainer : RabbitMqTestContainerFixture<ContainerBuilder, IContainer>, IMessageBrokerTestContainer
{
    private const ushort AmqpPort = 5672;
    private const ushort ManagementPort = 15672;

    // The base fixture creates each scope's virtual host with rabbitmqctl, and lavinmqctl takes the same commands.
    private readonly ContainerBuilder _builder = new ContainerBuilder("cloudamqp/lavinmq:2.12.1")
        .WithPortBinding(AmqpPort, true)
        .WithPortBinding(ManagementPort, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Finished startup"))
        .WithStartupCallback((container, cancellationToken) =>
            container.ExecAsync(["ln", "-sf", "/usr/bin/lavinmqctl", "/usr/local/bin/rabbitmqctl"], cancellationToken));

    protected override ContainerBuilder Configure() => _builder;

    public override string ConnectionStringKey => TestHostConnectionStrings.RabbitMq;

    public override string ConnectionString => $"amqp://guest:guest@{Container.Hostname}:{Container.GetMappedPublicPort(AmqpPort)}/";

    public Uri ManagementUri => new UriBuilder(Uri.UriSchemeHttp, Container.Hostname, Container.GetMappedPublicPort(ManagementPort)).Uri;

    public bool HoldsMessagesForLater => false;

    public Task RunBrokerCommandAsync(params string[] arguments) => BrokerCommand.RunAsync(Container, arguments);
}
