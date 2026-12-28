using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orders.Application.Payments;
using ServiceDefaults;
using Varig;
using Vulthil.Extensions.Testing;
using Vulthil.Messaging.TestHarness;
using Vulthil.xUnit;
using Vulthil.xUnit.Fixtures;

namespace Orders.Tests.Fixtures;

/// <summary>
/// Boots the same production composition with the RabbitMQ transport swapped for the in-memory test harness. It
/// consumes only the PostgreSQL container: the Orders sends to a queue of the Shipments service, which no broker in
/// this test run hosts, so the harness captures the send instead. The payment provider records its refunds. Varig's
/// background services pause during the reset between tests, as in <see cref="OrdersWebApplicationFactory"/>.
/// </summary>
public sealed class HarnessWebApplicationFactory : BaseWebApplicationFactory<Program>
{
    public HarnessWebApplicationFactory(OrdersContainerHost containerHost) : base(containerHost) =>
        PauseDuringReset(type => type.Assembly == typeof(VarigBuilder).Assembly);

    protected override bool ShouldUseContainer(ITestContainer container) => container is PostgreSqlTestContainer;

    protected override void ConfigureCustomWebHost(IWebHostBuilder builder)
    {
        // No broker is consumed, so the RabbitMQ client gets a placeholder connection string; the swapped transport
        // never opens it.
        builder.UseSetting($"ConnectionStrings:{ServiceNames.RabbitMqServiceName}", "amqp://guest:guest@localhost:5672");
        builder.ConfigureServices(services =>
        {
            services.ReplaceTransportWithTestHarness();
            services.AddSingleton<InMemoryPaymentProvider>();
            services.AddSingleton<IResettableTestState>(provider => provider.GetRequiredService<InMemoryPaymentProvider>());
            services.Replace(ServiceDescriptor.Singleton<IPaymentProvider>(provider => provider.GetRequiredService<InMemoryPaymentProvider>()));
        });
    }
}
