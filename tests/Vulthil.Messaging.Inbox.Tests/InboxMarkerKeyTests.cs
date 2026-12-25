using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.Inbox.Tests;

/// <summary>
/// Pins what a marker key tells apart, and its exact text: a changed text makes every recorded marker unreadable.
/// </summary>
public sealed class InboxMarkerKeyTests : BaseUnitTestCase
{
    private const int MarkerColumnLength = 256;
    private const int ScopeLength = 33;

    [Fact]
    public void TheTextOfAMarkerKeyIsPinned()
    {
        // Act
        var markerKey = InboxMarkerKey.For(ContextOf<EmailConsumer, OrderPlaced>(new OrderPlaced()), "order-42");

        // Assert
        markerKey.ShouldBe("81096b22fbf9fed17cb8c3509fab93f9:order-42");
    }

    [Fact]
    public void TheMarkerKeyOfAGenericConsumerHoldsNoAssemblyVersion()
    {
        // Act
        var markerKey = InboxMarkerKey.For(ContextOf<GenericConsumer<OrderPlaced>, OrderPlaced>(new OrderPlaced()), "order-42");

        // Assert
        markerKey.ShouldBe("535c49feb05b4764e67d3bfd72d0ed11:order-42");
    }

    [Fact]
    public void ARedeliveryToTheSameConsumerHasTheSameMarkerKey()
    {
        // Act
        var first = InboxMarkerKey.For(ContextOf<EmailConsumer, OrderPlaced>(new OrderPlaced()), "order-42");
        var redelivery = InboxMarkerKey.For(ContextOf<EmailConsumer, OrderPlaced>(new OrderPlaced()), "order-42");

        // Assert
        redelivery.ShouldBe(first);
    }

    [Fact]
    public void TwoConsumersOfOneMessageHaveDifferentMarkerKeys()
    {
        // Act
        var email = InboxMarkerKey.For(ContextOf<EmailConsumer, OrderPlaced>(new OrderPlaced()), "order-42");
        var invoice = InboxMarkerKey.For(ContextOf<InvoiceConsumer, OrderPlaced>(new OrderPlaced()), "order-42");

        // Assert
        invoice.ShouldNotBe(email);
    }

    [Fact]
    public void TwoMessageTypesOfOneConsumerHaveDifferentMarkerKeys()
    {
        // Act
        var placed = InboxMarkerKey.For(ContextOf<EmailConsumer, OrderPlaced>(new OrderPlaced()), "order-42");
        var shipped = InboxMarkerKey.For(ContextOf<EmailConsumer, OrderShipped>(new OrderShipped()), "order-42");

        // Assert
        shipped.ShouldNotBe(placed);
    }

    [Fact]
    public void TwoMessageTypesDeliveredToOneBaseTypeRegistrationHaveDifferentMarkerKeys()
    {
        // Act
        var placed = InboxMarkerKey.For(ContextOf<EmailConsumer, IOrderEvent>(new OrderPlaced()), "order-42");
        var shipped = InboxMarkerKey.For(ContextOf<EmailConsumer, IOrderEvent>(new OrderShipped()), "order-42");

        // Assert
        shipped.ShouldNotBe(placed);
    }

    [Fact]
    public void TwoMessageTypesHaveDifferentMarkerKeysWhenTheTransportSetsNoConsumerType()
    {
        // Act
        var placed = InboxMarkerKey.For(ContextOf(new OrderPlaced(), consumerType: null), "order-42");
        var shipped = InboxMarkerKey.For(ContextOf(new OrderShipped(), consumerType: null), "order-42");

        // Assert
        shipped.ShouldNotBe(placed);
    }

    [Theory]
    [InlineData(MarkerColumnLength - ScopeLength)]
    [InlineData(MarkerColumnLength - ScopeLength + 1)]
    [InlineData(MarkerColumnLength)]
    [InlineData(MarkerColumnLength * 10)]
    public void ALongIdempotencyKeyFitsTheMarkerColumnAndStaysUnique(int length)
    {
        // Arrange
        var context = ContextOf<EmailConsumer, OrderPlaced>(new OrderPlaced());
        var sharedStart = new string('x', length - 1);

        // Act
        var first = InboxMarkerKey.For(context, sharedStart + "1");
        var second = InboxMarkerKey.For(context, sharedStart + "2");

        // Assert
        first.Length.ShouldBeLessThanOrEqualTo(MarkerColumnLength);
        second.ShouldNotBe(first);
    }

    private static MessageContext<TMessage> ContextOf<TConsumer, TMessage>(TMessage message)
        where TMessage : notnull => ContextOf(message, typeof(TConsumer));

    private static MessageContext<TMessage> ContextOf<TMessage>(TMessage message, Type? consumerType)
        where TMessage : notnull => new()
        {
            Message = message,
            ConsumerType = consumerType,
            RoutingKey = string.Empty,
            Headers = new Dictionary<string, object?>(),
        };

    public interface IOrderEvent;

    public sealed record OrderPlaced : IOrderEvent;

    public sealed record OrderShipped : IOrderEvent;

    public sealed class EmailConsumer : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class InvoiceConsumer : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class GenericConsumer<TMessage> : IConsumer<TMessage>
        where TMessage : notnull
    {
        public Task ConsumeAsync(IMessageContext<TMessage> messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
