using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests.Fixtures;

internal interface IMessageBrokerTestContainer : ITestContainer, ITestContainerScopeProvider
{
    /// <summary>
    /// Gets the address of the broker's management HTTP API on the host. The port is mapped to a random host port, so
    /// a test sets it as <c>RabbitMqTransportOptions.ManagementUri</c>.
    /// </summary>
    Uri ManagementUri { get; }

    /// <summary>
    /// Gets a value indicating whether the broker holds a message until its delivery time. A test skips itself when the
    /// broker does not do what the test needs.
    /// </summary>
    bool HoldsMessagesForLater { get; }

    /// <summary>
    /// Runs a <c>rabbitmqctl</c> command in the broker container.
    /// </summary>
    Task RunBrokerCommandAsync(params string[] arguments);
}
