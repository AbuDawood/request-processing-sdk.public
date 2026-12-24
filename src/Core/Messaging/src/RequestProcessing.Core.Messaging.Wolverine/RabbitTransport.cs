using Wolverine;
using Wolverine.Configuration;
using Wolverine.RabbitMQ;
using Wolverine.RabbitMQ.Internal;

namespace RequestProcessing.Core.Messaging.Wolverine;

/// <summary>Installs the broker endpoint for a single SQL-backed producer or listener.</summary>
internal static class RabbitTransport
{
    /// <summary>Configures the verified endpoint before Wolverine can start a broker connection.</summary>
    /// <param name="options">Isolated runtime with SQL storage already selected.</param>
    /// <param name="route">Independently chosen route and role credentials.</param>
    /// <param name="producer">Selects a single sender or listener.</param>
    internal static void Configure(WolverineOptions options, SqlMessageRoute route, bool producer)
    {
        var broker = route.Rabbit!;
        var expression = options.UseRabbitMq(factory =>
        {
            factory.HostName = broker.Host;
            factory.Port = broker.Port;
            factory.VirtualHost = broker.VirtualHost;
            factory.Ssl.Enabled = broker.Tls;
            factory.Ssl.ServerName = broker.Host;
            (factory.UserName, factory.Password) = broker.Login(producer);
        }).DisableSystemRequestReplyQueueDeclaration().DisableDeadLetterQueueing().ConfigureChannelCreation(channel =>
        {
            channel.PublisherConfirmationsEnabled = true;
            channel.PublisherConfirmationTrackingEnabled = true;
        });
        var transport = options.Transports.OfType<RabbitMqTransport>().Single();
        transport.AutoProvision = false;
        transport.AutoPurgeAllQueues = false;
        var queue = transport.EndpointForQueue(route.QueueName);
        // Require the selected host settings to express durability before ServerlessWithOutbox
        // applies its late policy, which can silently upgrade an inline sending endpoint.
        queue.Mode = EndpointMode.BufferedInMemory;
        IDelayedEndpointConfiguration configuration;
        if (producer)
        {
            expression.UseSenderConnectionOnly();
            var sender = options.PublishMessage<DurableMessage>().ToRabbitQueue(route.QueueName).ExternallyOwned();
            if (broker.Sender == null)
            {
                sender.UseDurableOutbox();
            }
            else
            {
                broker.Sender(sender);
            }
            configuration = sender;
        }
        else
        {
            expression.UseListenerConnectionOnly();
            var listener = options.ListenToRabbitQueue(route.QueueName).ExternallyOwned();
            if (broker.Listener == null)
            {
                listener.UseDurableInbox();
            }
            else
            {
                broker.Listener(listener);
            }
            configuration = listener;
        }
        configuration.Apply();
        Verify(options, route, producer);
    }

    /// <summary>Verifies the actual broker connection, publisher confirmations and single external destination.</summary>
    /// <param name="options">Wolverine configuration of this isolated runtime.</param>
    /// <param name="route">Approved SQL storage and transport settings.</param>
    /// <param name="producer">True for the sole sender.</param>
    internal static void Verify(WolverineOptions options, SqlMessageRoute route, bool producer)
    {
        var broker = route.Rabbit!;
        var transport = options.Transports.OfType<RabbitMqTransport>().Single();
        var factory = transport.ConnectionFactory;
        var channel = new WolverineRabbitMqChannelOptions();
        transport.ChannelCreationOptions?.Invoke(channel);
        if (transport.AutoProvision || transport.AutoPurgeAllQueues ||
            !channel.PublisherConfirmationsEnabled || !channel.PublisherConfirmationTrackingEnabled ||
            factory == null || factory.HostName != broker.Host || factory.Port != broker.Port || factory.VirtualHost != broker.VirtualHost ||
            factory.Ssl.Enabled != broker.Tls || broker.Tls && factory.Ssl.ServerName != broker.Host ||
            options.Durability.Mode != (producer ? DurabilityMode.ServerlessWithOutbox : DurabilityMode.Solo) ||
            options.Transports.AllEndpoints().OfType<RabbitMqEndpoint>().ToArray() is not [RabbitMqQueue queue] ||
            !Matches(queue, route, producer))
        {
            throw new InvalidOperationException("Expected one confirmed, durable RabbitMQ route.");
        }
    }

    /// <summary>Checks the effective direction, address, storage mode and externally owned queue.</summary>
    /// <param name="endpoint">Actual Wolverine transport endpoint.</param>
    /// <param name="route">Expected transaction and destination.</param>
    /// <param name="producer">True when checking a publishing route.</param>
    /// <returns>True only for the selected durable queue without inline, purge or automatic removal.</returns>
    internal static bool Matches(Endpoint endpoint, SqlMessageRoute route, bool producer) =>
        endpoint is RabbitMqQueue
        {
            Mode: EndpointMode.Durable, IsDurable: true, IsExternallyOwned: true,
            IsExclusive: false, AutoDelete: false, PurgeOnStartup: false, IsUsedForReplies: false
        } queue &&
        queue.IsListener != producer && queue.QueueName == route.QueueName && queue.Uri == route.Destination &&
        !queue.OutgoingRules.Any() && !queue.IncomingRules.Any() && string.IsNullOrEmpty(queue.ExchangeName) &&
        !queue.Bindings().Any() && (!producer || !queue.SendsInline);
}
