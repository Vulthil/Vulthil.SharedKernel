using Orders.Endpoints;
using Orders.ExternalServices;
using Varig;
using Vulthil.xUnit;

namespace Orders.Tests.Fixtures;

/// <summary>
/// Boots the Orders sample against the shared <see cref="OrdersContainerHost"/> containers: each test class gets its
/// own PostgreSQL database and RabbitMQ virtual host, so classes using this factory run in parallel without
/// interfering. The two external HTTP services are replaced by HTTP mocks that each test configures. Varig's background
/// services pause during the reset between tests: a checkout saga that still saves its last step can deadlock with it.
/// </summary>
public sealed class OrdersWebApplicationFactory : BaseWebApplicationFactory<Program>
{
    public OrdersWebApplicationFactory(OrdersContainerHost containerHost) : base(containerHost)
    {
        AddHttpMock<IShippingRatesClient>();
        AddHttpMock(GetStock.InventoryClientName);
        PauseDuringReset(type => type.Assembly == typeof(VarigBuilder).Assembly);
    }
}
