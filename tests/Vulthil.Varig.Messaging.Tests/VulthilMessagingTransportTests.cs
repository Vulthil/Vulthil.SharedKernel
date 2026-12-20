using Microsoft.Extensions.DependencyInjection;
using Varig.Messaging;
using Varig.Testing;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Varig.Messaging.Tests;

/// <summary>
/// Pins how a message that a workflow sends leaves Varig's outbox on the Vulthil.Messaging bus: published by default,
/// sent to the endpoint set for its type, always with Varig's message id and the workflow id.
/// </summary>
public sealed class VulthilMessagingTransportTests : BaseUnitTestCase
{
    private static readonly Uri ShippingQueue = new("queue:shipping");

    [Fact]
    public async Task AMessageThatAWorkflowSendsIsPublishedWithVarigsMessageIdAndTheWorkflowId()
    {
        // Arrange
        await using var application = BusApplication.Create();

        // Act
        await application.Workflows.StartAsync<ShippingWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);

        // Assert
        var published = application.Harness.Published<ShipOrder>().ShouldHaveSingleItem();
        published.Message.ShouldBe(new ShipOrder("order-1"));
        published.Envelope.MessageId.ShouldBe("order-1:ship");
        published.Envelope.Headers.ShouldNotBeNull()["varig-workflow-id"]?.ToString().ShouldBe("order-1");
        application.Harness.Sent<ShipOrder>().ShouldBeEmpty();
    }

    [Fact]
    public async Task AMessageWithAnEndpointIsSentToItInsteadOfPublished()
    {
        // Arrange
        await using var application = BusApplication.Create(
            varig => varig.UseVulthilMessaging(messaging => messaging.SendTo<ShipOrder>(ShippingQueue)));

        // Act
        await application.Workflows.StartAsync<ShippingWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);

        // Assert
        var sent = application.Harness.Sent<ShipOrder>().ShouldHaveSingleItem();
        sent.DestinationAddress.ShouldBe(ShippingQueue);
        sent.Envelope.MessageId.ShouldBe("order-1:ship");
        application.Harness.Published<ShipOrder>().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASecondUseOfTheBusKeepsTheEndpointsOfTheFirst()
    {
        // Arrange
        await using var application = BusApplication.Create(
            varig => varig
                .UseVulthilMessaging(messaging => messaging.SendTo<ShipOrder>(ShippingQueue))
                .UseVulthilMessaging());

        // Act
        await application.Workflows.StartAsync<ShippingWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);

        // Assert
        application.Harness.Sent<ShipOrder>().ShouldHaveSingleItem().DestinationAddress.ShouldBe(ShippingQueue);
    }

    [Fact]
    public async Task APublishThatTheTransportRejectsFailsTheSendSoTheMessageStaysInTheOutbox()
    {
        // Arrange
        GetMock<ITransportPublisher>()
            .Setup(publisher => publisher.PublishAsync(It.IsAny<object>(), It.IsAny<PublishContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The broker refused the message."));
        await using var workflows = WorkflowTestHost.Create(
            varig => varig.AddMessage<ShipOrder>().UseVulthilMessaging(),
            services => services
                .AddSingleton(GetMock<ITransportPublisher>().Object)
                .AddSingleton(GetMock<ITransportSendEndpointProvider>().Object));
        var message = new OutgoingMessage
        {
            MessageId = "order-1:ship",
            WorkflowId = "order-1",
            MessageName = nameof(ShipOrder),
            MessageType = typeof(ShipOrder),
            Message = new ShipOrder("order-1"),
            Payload = "{}",
            CreatedAt = DateTimeOffset.UnixEpoch,
        };

        // Act
        var send = () => workflows.Services.GetRequiredService<IMessageTransport>().SendAsync(message, CancellationToken);

        // Assert
        (await send.ShouldThrowAsync<InvalidOperationException>()).Message.ShouldBe("The broker refused the message.");
    }
}
