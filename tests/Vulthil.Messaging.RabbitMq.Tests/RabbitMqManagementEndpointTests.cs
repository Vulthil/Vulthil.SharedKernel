using RabbitMQ.Client;
using Vulthil.Messaging.RabbitMq.Management;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqManagementEndpointTests : BaseUnitTestCase
{
    private static ConnectionFactory CreateFactory(bool tls = false)
    {
        var factory = new ConnectionFactory
        {
            HostName = "broker.local",
            UserName = "orders-service",
            Password = "amqp-secret",
            VirtualHost = "shop",
        };
        factory.Ssl.Enabled = tls;
        return factory;
    }

    [Fact]
    public void WithoutManagementUriTheAmqpHostOnTheHttpPortIsUsed()
    {
        // Act
        var endpoint = RabbitMqManagementEndpoint.Create(null, CreateFactory());

        // Assert
        endpoint.BaseUri.ShouldBe(new Uri("http://broker.local:15672/"));
        endpoint.UserName.ShouldBe("orders-service");
        endpoint.Password.ShouldBe("amqp-secret");
        endpoint.VirtualHost.ShouldBe("shop");
    }

    [Fact]
    public void WithoutManagementUriATlsConnectionUsesTheHttpsPort()
    {
        // Act
        var endpoint = RabbitMqManagementEndpoint.Create(null, CreateFactory(tls: true));

        // Assert
        endpoint.BaseUri.ShouldBe(new Uri("https://broker.local:15671/"));
    }

    [Fact]
    public void ManagementUriReplacesTheAddressAndKeepsTheAmqpLogin()
    {
        // Act
        var endpoint = RabbitMqManagementEndpoint.Create(new Uri("https://management.local/rabbitmq"), CreateFactory());

        // Assert
        endpoint.BaseUri.ShouldBe(new Uri("https://management.local/rabbitmq/"));
        endpoint.UserName.ShouldBe("orders-service");
        endpoint.Password.ShouldBe("amqp-secret");
        endpoint.VirtualHost.ShouldBe("shop");
    }

    [Fact]
    public void UserInfoInTheManagementUriReplacesTheLoginAndLeavesTheAddress()
    {
        // Act
        var endpoint = RabbitMqManagementEndpoint.Create(new Uri("http://monitor:p%40ss%3Aword@management.local:8080/"), CreateFactory());

        // Assert
        endpoint.BaseUri.ShouldBe(new Uri("http://management.local:8080/"));
        endpoint.UserName.ShouldBe("monitor");
        endpoint.Password.ShouldBe("p@ss:word");
    }

    [Fact]
    public void AnUnknownConnectionFactoryWithoutManagementUriThrows()
    {
        // Act
        var create = () => RabbitMqManagementEndpoint.Create(null, GetMock<IConnectionFactory>().Object);

        // Assert
        create.ShouldThrow<InvalidOperationException>().Message.ShouldContain(nameof(RabbitMqTransportOptions.ManagementUri));
    }

    [Fact]
    public void ToStringDoesNotShowThePassword()
    {
        // Act
        var text = RabbitMqManagementEndpoint.Create(null, CreateFactory()).ToString() ?? string.Empty;

        // Assert
        text.ShouldNotContain("amqp-secret");
    }
}
