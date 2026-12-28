using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Varig;
using Varig.Testing;
using Vulthil.Messaging;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.TestHarness;
using Vulthil.Messaging.Transport;

namespace Vulthil.Varig.Messaging.Tests;

/// <summary>
/// An application with Varig on the Vulthil.Messaging test harness. Varig runs in a <see cref="WorkflowTestHost"/>, which
/// sends through the harness's transport, and the harness's <c>payments</c> queue gives its events to the host's client.
/// </summary>
internal sealed class BusApplication : IAsyncDisposable
{
    public const string PaymentsQueue = "payments";

    private readonly IHost _bus;

    private BusApplication(IHost bus, WorkflowTestHost workflows, FlakyWorkflowClient client)
    {
        _bus = bus;
        Workflows = workflows;
        Client = client;
    }

    public WorkflowTestHost Workflows { get; }

    public FlakyWorkflowClient Client { get; }

    public ITestHarness Harness => _bus.Services.GetRequiredService<ITestHarness>();

    public IPublisher Publisher => _bus.Services.GetRequiredService<IPublisher>();

    public static BusApplication Create(
        Action<VarigBuilder>? useMessaging = null,
        Action<RetryPolicyConfigurator>? configureRetry = null,
        Action<VarigBuilder>? configureVarig = null)
    {
        WorkflowTestHost? workflows = null;
        var client = new FlakyWorkflowClient(() => workflows!.Client);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddMessaging(messaging =>
        {
            messaging.ConfigureQueue(PaymentsQueue, queue => queue.AddWorkflowEvent<PaymentReceived>(configureRetry));
            messaging.UseTestHarness();
        });
        builder.Services.AddSingleton<IWorkflowClient>(client);
        var bus = builder.Build();
        workflows = WorkflowTestHost.Create(
            varig =>
            {
                varig
                    .AddWorkflow<ShippingWorkflow>()
                    .AddWorkflow<PaymentWorkflow>()
                    .AddWorkflow<TwoPaymentsWorkflow>()
                    .AddMessage<ShipOrder>()
                    .AddEvent<PaymentReceived>(payment => payment.OrderId!);
                (useMessaging ?? (static varig => varig.UseVulthilMessaging()))(varig);
                configureVarig?.Invoke(varig);
            },
            services => services
                .AddSingleton(bus.Services.GetRequiredService<ITransportPublisher>())
                .AddSingleton(bus.Services.GetRequiredService<ITransportSendEndpointProvider>()));
        return new BusApplication(bus, workflows, client);
    }

    public Task PublishAsync(PaymentReceived payment, string messageId, CancellationToken cancellationToken) =>
        Publisher.PublishAsync(
            payment,
            context =>
            {
                context.SetMessageId(messageId);
                return ValueTask.CompletedTask;
            },
            cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await Workflows.DisposeAsync();
        _bus.Dispose();
    }
}
