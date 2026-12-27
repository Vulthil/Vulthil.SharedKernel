using Testcontainers.RabbitMq;
using Vulthil.TestHost;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests.Fixtures;

internal sealed class RabbitMqTestContainer : RabbitMqTestContainerFixture<RabbitMqBuilder, RabbitMqContainer>, IMessageBrokerTestContainer
{
    private const ushort ManagementPort = 15672;

    private readonly RabbitMqBuilder _builder = new RabbitMqBuilder("rabbitmq:4-management")
        .WithUsername("guest")
        .WithPassword("guest")
        .WithPortBinding(ManagementPort, true);

    protected override RabbitMqBuilder Configure() => _builder;

    public override string ConnectionStringKey => TestHostConnectionStrings.RabbitMq;

    public override string ConnectionString => Container.GetConnectionString();

    public Uri ManagementUri => new UriBuilder(Uri.UriSchemeHttp, Container.Hostname, Container.GetMappedPublicPort(ManagementPort)).Uri;

    public bool HoldsMessagesForLater => true;

    public Task RunBrokerCommandAsync(params string[] arguments) => BrokerCommand.RunAsync(Container, arguments);
}
