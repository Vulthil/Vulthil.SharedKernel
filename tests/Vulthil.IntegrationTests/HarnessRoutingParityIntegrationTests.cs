using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.Messaging;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq;
using Vulthil.Messaging.TestHarness;
using Vulthil.xUnit;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Runs one application on the broker and on the test harness, and compares which queues get which messages with which
/// routing key. The harness has its own copy of the broker's routing rules, so this is what keeps the two the same.
/// </summary>
public sealed class HarnessRoutingParityIntegrationTests(IntegrationTestContainerHost containerHost) : BaseUnitTestCase
{
    private const string SharedExchange = "routing-parity-shared";

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private static readonly string?[] RoutingKeys =
    [
        null, "", "eu", "EU", "us", "paid", "eu.1", "EU.1", "us.1", "eu.", ".eu", "eu..paid", "eu.paid", "eu.1.paid", "eu.1.2.paid",
        "eu.paid.late", "us.1.late", "eu.*", "eu.#", "#", "*",
    ];

    [Fact]
    public async Task TheHarnessGivesTheSameMessagesToTheSameQueuesAsTheBroker()
    {
        // Arrange
        await using var broker = await CreateBrokerScopeAsync();
        var connection = (ITestContainerWithConnectionString)broker;

        // Act
        var onTheBroker = await RunApplicationAsync(
            messaging => messaging.UseRabbitMq(connection.ConnectionStringKey),
            (connection.ConnectionStringKey, connection.ConnectionString));
        var inTheHarness = await RunApplicationAsync(messaging => messaging.UseTestHarness());

        // Assert
        onTheBroker.ShouldNotBeEmpty();
        inTheHarness.Except(onTheBroker).ShouldBeEmpty();
        onTheBroker.Except(inTheHarness).ShouldBeEmpty();
        inTheHarness.Count.ShouldBe(onTheBroker.Count);
    }

    private async Task<ITestContainer> CreateBrokerScopeAsync()
    {
        var container = containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single();
        await containerHost.EnsureStartedAsync(container);

        var scope = ((ITestContainerScopeProvider)container).CreateScope($"routingparity_{Guid.NewGuid().ToString("N")[..8]}");
        await scope.InitializeAsync();
        return scope;
    }

    private async Task<IReadOnlyCollection<string>> RunApplicationAsync(
        Action<IMessagingConfigurator> useTransport,
        (string Key, string Value)? connectionString = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        if (connectionString is var (key, value))
        {
            builder.Configuration[$"ConnectionStrings:{key}"] = value;
        }

        var log = new DeliveryLog();
        builder.Services.AddSingleton(log);
        builder.AddMessaging(messaging =>
        {
            ConfigureApplication(messaging, log);
            useTransport(messaging);
        });

        using var host = builder.Build();
        await host.StartAsync(CancellationToken);
        await host.Services.GetRequiredService<ITransport>().WaitUntilReadyAsync(CancellationToken);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await PublishEveryCaseAsync(scope.ServiceProvider, log);
        }

        await log.EveryQueueIsDone.WaitAsync(Deadline, CancellationToken);
        await host.StopAsync(CancellationToken);
        return log.Deliveries;
    }

    private static void ConfigureApplication(IMessagingConfigurator messaging, DeliveryLog log)
    {
        messaging.ConfigureMessage<OnTopic>(message => message.ExchangeType = MessagingExchangeType.Topic);
        messaging.ConfigureMessage<OnDirect>(message => message.ExchangeType = MessagingExchangeType.Direct);
        messaging.ConfigureMessage<OnHeaders>(message => message.ExchangeType = MessagingExchangeType.Headers);
        messaging.ConfigureMessage<WithFormatter>(message =>
        {
            message.ExchangeType = MessagingExchangeType.Topic;
            message.UseRoutingKey(formatted => $"eu.{formatted.Case}");
        });
        messaging.ConfigureMessage<SharedFirst>(ShareExchange);
        messaging.ConfigureMessage<SharedSecond>(ShareExchange);
        messaging.ConfigureMessage<Quote>(message => message.ExchangeType = MessagingExchangeType.Topic);

        AddQueue<IOneWordQueue>(queue => Consume<IOneWordQueue, OnTopic>(queue, "eu.*"));
        AddQueue<IAnyWordsQueue>(queue => Consume<IAnyWordsQueue, OnTopic>(queue, "eu.#"));
        AddQueue<IWordsBetweenQueue>(queue => Consume<IWordsBetweenQueue, OnTopic>(queue, "eu.#.paid"));
        AddQueue<IWordsBeforeQueue>(queue => Consume<IWordsBeforeQueue, OnTopic>(queue, "*.#.paid"));
        AddQueue<IEveryKeyQueue>(queue => Consume<IEveryKeyQueue, OnTopic>(queue, "#"));
        AddQueue<ISingleWordQueue>(queue => Consume<ISingleWordQueue, OnTopic>(queue, "*"));
        AddQueue<ISeveralSubscriptionsQueue>(queue => Consume<ISeveralSubscriptionsQueue, OnTopic>(queue, "eu.*", "*.paid", "us.#"));
        AddQueue<IAutoSubscriptionQueue>(queue =>
        {
            Consume<IAutoSubscriptionQueue, OnTopic>(queue);
            Consume<IAutoSubscriptionQueue, OnDirect>(queue);
        });
        AddQueue<IOtherExchangesQueue>(queue =>
        {
            Consume<IOtherExchangesQueue, OnDirect>(queue, "eu", "eu.*");
            Consume<IOtherExchangesQueue, OnFanout>(queue, "eu");
            Consume<IOtherExchangesQueue, OnHeaders>(queue, "eu");
            Consume<IOtherExchangesQueue, WithFormatter>(queue, "eu.*");
        });
        AddQueue<ISharedExchangeQueue>(queue =>
        {
            Consume<ISharedExchangeQueue, SharedFirst>(queue, "first");
            Consume<ISharedExchangeQueue, SharedSecond>(queue, "second");
        });
        AddQueue<IQuotesQueue>(queue =>
        {
            queue.AddRequestConsumer<QuoteConsumer>();
            queue.Subscribe<Quote>("quote.*");
        });

        void AddQueue<TQueue>(Action<IQueueConfigurator> configure)
        {
            log.ExpectQueue();
            messaging.ConfigureQueue(typeof(TQueue).Name, queue =>
            {
                configure(queue);
                Consume<TQueue, Done>(queue);
            });
        }
    }

    private static void ShareExchange<TMessage>(MessageConfiguration<TMessage> message)
        where TMessage : notnull
    {
        message.Exchange = SharedExchange;
        message.ExchangeType = MessagingExchangeType.Direct;
    }

    private static void Consume<TQueue, TMessage>(IQueueConfigurator queue, params string[] patterns)
        where TMessage : RoutedMessage
    {
        queue.AddConsumer<Recorder<TQueue, TMessage>>();
        foreach (var pattern in patterns)
        {
            queue.Subscribe<TMessage>(pattern);
        }
    }

    private async Task PublishEveryCaseAsync(IServiceProvider services, DeliveryLog log)
    {
        var publisher = services.GetRequiredService<IPublisher>();
        foreach (var routingKey in RoutingKeys)
        {
            var name = routingKey is null ? "no key" : $"key '{routingKey}'";
            await PublishAsync(new OnTopic(name));
            await PublishAsync(new OnDirect(name));
            await PublishAsync(new OnFanout(name));
            await PublishAsync(new OnHeaders(name));
            await PublishAsync(new WithFormatter(name));
            await PublishAsync(new WithoutQueue(name));

            Task PublishAsync<TMessage>(TMessage message)
                where TMessage : notnull
                => PublishWithKeyAsync(message, routingKey);
        }

        foreach (var routingKey in new[] { "first", "second", "third" })
        {
            await PublishWithKeyAsync(new SharedFirst(routingKey), routingKey);
            await PublishWithKeyAsync(new SharedSecond(routingKey), routingKey);
        }

        var endpoint = await services.GetRequiredService<ISendEndpointProvider>().GetSendEndpointAsync(new Uri($"queue:{nameof(IOneWordQueue)}"), CancellationToken);
        await endpoint.SendAsync(new OnTopic("a send"), CancellationToken);

        foreach (var routingKey in new[] { "quote.eu", "other" })
        {
            var reply = await services.GetRequiredService<IRequester>().RequestAsync<Quote, Price>(
                new Quote(routingKey),
                context =>
                {
                    context.SetRoutingKey(routingKey);
                    context.SetTimeout(TimeSpan.FromSeconds(routingKey == "other" ? 1 : 30));
                    return ValueTask.CompletedTask;
                },
                CancellationToken);
            log.Add($"request '{routingKey}': {(reply.IsSuccess ? "reply" : reply.Error.Code)}");
        }

        // Each queue keeps the order, so everything that a queue got before this message is in the log when it arrives.
        await publisher.PublishAsync(new Done("done"), CancellationToken);

        Task PublishWithKeyAsync<TMessage>(TMessage message, string? routingKey)
            where TMessage : notnull
            => publisher.PublishAsync(
                message,
                context =>
                {
                    if (routingKey is not null)
                    {
                        context.SetRoutingKey(routingKey);
                    }

                    return ValueTask.CompletedTask;
                },
                CancellationToken);
    }

    public abstract record RoutedMessage(string Case);
    public sealed record OnTopic(string Case) : RoutedMessage(Case);
    public sealed record OnDirect(string Case) : RoutedMessage(Case);
    public sealed record OnFanout(string Case) : RoutedMessage(Case);
    public sealed record OnHeaders(string Case) : RoutedMessage(Case);
    public sealed record WithFormatter(string Case) : RoutedMessage(Case);
    public sealed record WithoutQueue(string Case) : RoutedMessage(Case);
    public sealed record SharedFirst(string Case) : RoutedMessage(Case);
    public sealed record SharedSecond(string Case) : RoutedMessage(Case);
    public sealed record Done(string Case) : RoutedMessage(Case);
    public sealed record Quote(string Case);
    public sealed record Price(decimal Amount);

    public interface IOneWordQueue;
    public interface IAnyWordsQueue;
    public interface IWordsBetweenQueue;
    public interface IWordsBeforeQueue;
    public interface IEveryKeyQueue;
    public interface ISingleWordQueue;
    public interface ISeveralSubscriptionsQueue;
    public interface IAutoSubscriptionQueue;
    public interface IOtherExchangesQueue;
    public interface ISharedExchangeQueue;
    public interface IQuotesQueue;

    public sealed class Recorder<TQueue, TMessage>(DeliveryLog log) : IConsumer<TMessage>
        where TMessage : RoutedMessage
    {
        public Task ConsumeAsync(IMessageContext<TMessage> messageContext, CancellationToken cancellationToken = default)
        {
            if (messageContext.Message is Done)
            {
                log.CompleteQueue();
            }
            else
            {
                log.Add($"{typeof(TQueue).Name} got {typeof(TMessage).Name} with {messageContext.Message.Case}, routing key '{messageContext.RoutingKey}'");
            }

            return Task.CompletedTask;
        }
    }

    public sealed class QuoteConsumer(DeliveryLog log) : IRequestConsumer<Quote, Price>
    {
        public Task<Price> ConsumeAsync(IMessageContext<Quote> messageContext, CancellationToken cancellationToken = default)
        {
            log.Add($"quote '{messageContext.Message.Case}', routing key '{messageContext.RoutingKey}', reply address {(messageContext.ResponseAddress is null ? "missing" : "set")}");
            return Task.FromResult(new Price(1m));
        }
    }

    public sealed class DeliveryLog
    {
        private readonly ConcurrentQueue<string> _deliveries = new();
        private readonly TaskCompletionSource _everyQueueIsDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _openQueues;

        public IReadOnlyCollection<string> Deliveries => [.. _deliveries];

        public Task EveryQueueIsDone => _everyQueueIsDone.Task;

        public void Add(string delivery) => _deliveries.Enqueue(delivery);

        public void ExpectQueue() => _openQueues++;

        public void CompleteQueue()
        {
            if (Interlocked.Decrement(ref _openQueues) == 0)
            {
                _everyQueueIsDone.TrySetResult();
            }
        }
    }
}
