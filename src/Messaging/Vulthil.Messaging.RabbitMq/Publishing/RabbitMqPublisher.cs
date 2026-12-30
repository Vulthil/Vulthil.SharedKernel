using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.RabbitMq.Logging;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.RabbitMq.Publishing;

internal sealed class RabbitMqPublisher : ITransportPublisher, IInternalPublisher
{
    private readonly IMessageConfigurationProvider _messageConfigurationProvider;
    private readonly ILogger<RabbitMqPublisher> _logger;
    private readonly RabbitMqChannelPool _channelPool;
    private readonly IConnection _connection;

    private readonly ConcurrentDictionary<string, bool> _knownExchanges = new();

    public RabbitMqPublisher(
        IMessageConfigurationProvider messageConfigurationProvider,
        RabbitMqChannelPool channelPool,
        IConnection connection,
        ILogger<RabbitMqPublisher> logger)
    {
        _messageConfigurationProvider = messageConfigurationProvider;
        _channelPool = channelPool;
        _connection = connection;
        _logger = logger;
    }

    /// <remarks>
    /// Publishes pub/sub over the message's fanout/topic exchange. Publisher confirmations (with tracking) make the
    /// awaited <c>BasicPublishAsync</c> wait for the broker ack and throw on a nack. The publish is not mandatory
    /// because zero bound subscribers is normal for pub/sub; broker confirms still guard against broker-side loss.
    /// Channels come from a bounded pool — each leased channel is used non-concurrently and returned for reuse, or
    /// discarded if it faults.
    /// </remarks>
    public Task InternalPublishAsync(
        RabbitMqOutgoingMessage message,
        MessageConfiguration messageConfiguration,
        CancellationToken cancellationToken)
        => PublishOnPooledChannelAsync(message, messageConfiguration, cancellationToken);

    /// <remarks>
    /// A send goes via the broker's default exchange, which always routes by queue name, and a retry copy via its queue's
    /// retry exchange; the consuming side owns the destination queue, so it is not declared here. The message is
    /// mandatory, so a missing destination queue makes the broker return it and the awaited confirm throw a
    /// <c>PublishReturnException</c>. A missing retry exchange closes the leased channel instead, which is then discarded.
    /// </remarks>
    public Task InternalSendAsync(
        RabbitMqOutgoingMessage message,
        CancellationToken cancellationToken)
        => PublishOnPooledChannelAsync(message, exchangeConfiguration: null, cancellationToken);

    public async Task PublishAsync(object message, PublishContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(context);

        var messageConfiguration = _messageConfigurationProvider.GetMessageConfiguration(message.GetType());
        var publish = RabbitMqOutgoingMessages.Publish(message, context, messageConfiguration, _messageConfigurationProvider.JsonSerializerOptions);

        await publish.RunInActivityAsync(() =>
        {
            MessagingLog.Publishing(_logger, publish.Ids.UrnString, publish.Message.Exchange, publish.Message.RoutingKey, publish.Ids.MessageId);
            return InternalPublishAsync(publish.Message, messageConfiguration, cancellationToken);
        }).ConfigureAwait(false);
    }

    private async Task PublishOnPooledChannelAsync(
        RabbitMqOutgoingMessage message,
        MessageConfiguration? exchangeConfiguration,
        CancellationToken cancellationToken)
    {
        DelayedDeliverySupport.ThrowIfUnsupported(_connection, message);

        var channel = await _channelPool.LeaseAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (exchangeConfiguration is not null)
            {
                await EnsureExchangeTopologyAsync(channel, message.Exchange, exchangeConfiguration, cancellationToken).ConfigureAwait(false);
            }

            await channel.BasicPublishAsync(message.Exchange, message.RoutingKey, message.Mandatory, message.Properties, message.Body, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The exchange may be gone (an auto-delete exchange, or one deleted on the broker), and a publish does not
            // recreate it, so the next publish declares it again; declaring an exchange is idempotent.
            _knownExchanges.TryRemove(message.Exchange, out _);
            await ReturnOrDiscardAsync(channel).ConfigureAwait(false);
            throw;
        }

        await _channelPool.ReturnAsync(channel).ConfigureAwait(false);
    }

    private async ValueTask EnsureExchangeTopologyAsync(IChannel channel, string exchange, MessageConfiguration messageConfiguration, CancellationToken cancellationToken)
    {
        if (_knownExchanges.ContainsKey(exchange))
        {
            return;
        }

        // ExchangeDeclare is idempotent, so a concurrent first-publish burst that declares the same exchange on
        // several pooled channels is harmless; the cache then short-circuits subsequent publishes.
        await RabbitMqDeclareRefusal.DeclareOrExplainAsync(
            () => channel.ExchangeDeclareAsync(
                exchange: exchange,
                type: messageConfiguration.ExchangeType.ToRabbitExchangeType(),
                durable: messageConfiguration.Durable,
                autoDelete: messageConfiguration.AutoDelete,
                arguments: messageConfiguration.Arguments,
                cancellationToken: cancellationToken),
            reason => MessagingLog.PublishedExchangeSettingsRefused(_logger, exchange, reason)).ConfigureAwait(false);

        _knownExchanges.TryAdd(exchange, true);
        MessagingLog.ExchangeDeclared(_logger, exchange, messageConfiguration.ExchangeType);
    }

    /// <summary>
    /// Returns a channel to the pool when it is still open and discards it only when a genuine fault has closed it.
    /// A returned (unroutable mandatory send) or nacked publish surfaces as an exception but leaves the channel
    /// healthy, so discarding it would churn the pool on every unroutable message; a closed channel is faulted and
    /// must not be reused.
    /// </summary>
    private ValueTask ReturnOrDiscardAsync(IChannel channel)
        => channel.IsOpen ? _channelPool.ReturnAsync(channel) : _channelPool.DiscardAsync(channel);
}
