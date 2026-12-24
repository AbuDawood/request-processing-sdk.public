using RequestProcessing.Core.Messaging.Wolverine;
using Wolverine;
using Wolverine.RabbitMQ;
using Wolverine.RabbitMQ.Internal;
using Xunit;

namespace RequestProcessing.Core.Messaging.UnitTests;

/// <summary>Exercises actual Wolverine endpoint configuration without starting any connection.</summary>
public sealed class RabbitMessageTests
{
    private const string Host = "127.0.0.1";
    private const string Site = "rpsf8c0123456789abcdef";
    private const string Queue = Site + "_incoming";
    private const string Unit = "workflow.events";

    private static SqlMessageRoute Route(string host = Host, int port = 5672, bool tls = false,
        string site = Site, string queue = Queue, string unit = Unit,
        Func<bool, (string, string)>? login = null, Action<RabbitMqSubscriberConfiguration>? sender = null,
        Action<RabbitMqListenerConfiguration>? listener = null) =>
        new(unit, new RabbitMessageRoute(host, port, tls, site, queue,
            login ?? (producer => (producer ? "writer" : "listener", "synthetic")), sender, listener));

    private static WolverineOptions Options(bool producer)
    {
        var options = new WolverineOptions();
        options.Durability.Mode = producer ? DurabilityMode.ServerlessWithOutbox : DurabilityMode.Solo;
        return options;
    }

    /// <summary>Prevents a different destination, transaction owner or SQL-only route from inheriting a stored obligation.</summary>
    [Fact]
    public void ScopeBindsPhysicalRouteWithoutResolvingCredentials()
    {
        var initial = Route(login: _ => throw new InvalidOperationException());
        Assert.True(initial.IsRabbit);
        Assert.Equal("rmqdb1c928280050c97c827674cbd8a", initial.Scope);
        Assert.Equal(initial.Scope + "_send", initial.ProducerSchema);
        Assert.Equal(initial.Scope + "_receive", initial.ConsumerSchema);
        Assert.Equal(Queue, initial.QueueName);
        Assert.Equal(new Uri("rabbitmq://queue/" + Queue), initial.Destination);
        Assert.Equal(initial.Scope, Route(login: _ => ("rotated", "secret")).Scope);
        Assert.Throws<ArgumentException>(() => new SqlMessageRoute(initial.Scope, Unit));
        Assert.False(new SqlMessageRoute("rmqvalid", Unit).IsRabbit);
        var alternatives = new[] { Route(host: "localhost"), Route(port: 5673), Route(tls: true),
            Route(site: Site + "b"), Route(queue: Queue + "b"), Route(unit: "other.sender") };
        Assert.DoesNotContain(initial.Scope, alternatives.Select(r => r.Scope));
        Assert.Equal(alternatives.Length, alternatives.DistinctBy(r => r.Scope).Count());
    }

    /// <summary>Rejects credentials in addresses, ambiguous resources and external cleartext connections.</summary>
    [Fact]
    public void RejectsInvalidDeployment()
    {
        Assert.Throws<ArgumentException>(() => Route(host: "broker.example"));
        Assert.Throws<ArgumentException>(() => Route(host: "user:secret@host", tls: true));
        Assert.Throws<ArgumentException>(() => Route(host: "BROKER", tls: true));
        Assert.Throws<ArgumentException>(() => Route(port: 0));
        Assert.Throws<ArgumentException>(() => Route(port: 65536));
        Assert.Throws<ArgumentException>(() => Route(site: "/"));
        Assert.Throws<ArgumentException>(() => Route(queue: "other/queue"));
        Assert.Throws<ArgumentException>(() => Route(queue: "amq.reserved"));
        Assert.Throws<ArgumentException>(() => Route(unit: "bad"));
        Assert.Throws<ArgumentNullException>(() => new RabbitMessageRoute(Host, 5672, false, Site, Queue, null!));
    }

    /// <summary>Requires actual durable Wolverine endpoints for both host callbacks and default configuration.</summary>
    /// <param name="producer">Selects the sender or listener connection.</param>
    /// <param name="custom">Installs explicit host configuration.</param>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ChecksRoleAndEndpoint(bool producer, bool custom)
    {
        var roles = new List<bool>();
        var route = Route(host: "broker.example", port: 5671, tls: true, login: role =>
        {
            roles.Add(role);
            return ("approved", "synthetic");
        }, sender: custom ? x => x.UseDurableOutbox() : null,
            listener: custom ? x => x.UseDurableInbox() : null);
        var options = Options(producer);
        RabbitTransport.Configure(options, route, producer);
        Assert.Equal([producer], roles);
        var queue = Assert.Single(options.Transports.AllEndpoints().OfType<RabbitMqQueue>());
        Assert.True(RabbitTransport.Matches(queue, route, producer));
        Assert.False(RabbitTransport.Matches(queue, Route(queue: "other"), producer));
        Assert.False(RabbitTransport.Matches(queue, route, !producer));
        var transport = Assert.Single(options.Transports.OfType<RabbitMqTransport>());
        transport.ConnectionFactory!.VirtualHost = "wrong";
        Assert.Throws<InvalidOperationException>(() => RabbitTransport.Verify(options, route, producer));
        transport.ConnectionFactory.VirtualHost = Site;
        transport.ChannelCreationOptions = null;
        Assert.Throws<InvalidOperationException>(() => RabbitTransport.Verify(options, route, producer));
    }

    /// <summary>Rejects invalid host endpoint choices before runtime policies can override them.</summary>
    [Fact]
    public void RefusesInlineBufferedAndTemporaryQueues()
    {
        static void Reject(bool producer, SqlMessageRoute route) =>
            Assert.Throws<InvalidOperationException>(() => RabbitTransport.Configure(Options(producer), route, producer));
        Reject(true, Route(sender: x => x.SendInline()));
        Reject(true, Route(sender: x => x.BufferedInMemory()));
        Reject(true, Route(sender: x =>
        {
            x.UseDurableOutbox();
            x.CustomizeOutgoing(message => message.Destination = new Uri("rabbitmq://queue/other"));
        }));
        Reject(true, Route(sender: _ => { }));
        Reject(false, Route(listener: x => x.ProcessInline()));
        Reject(false, Route(listener: x => x.BufferedInMemory()));
        Reject(false, Route(listener: x => x.ConfigureQueue(q => q.AutoDelete = true).UseDurableInbox()));
    }

    /// <summary>Prevents credential-provider diagnostics from crossing the adapter boundary.</summary>
    [Fact]
    public void RejectsMissingAndLeakedCredentials()
    {
        var fault = Route(login: _ => throw new InvalidOperationException("private-marker"));
        var error = Assert.Throws<InvalidOperationException>(() => RabbitTransport.Configure(Options(true), fault, true));
        Assert.DoesNotContain("private-marker", error.ToString());
        Assert.Throws<InvalidOperationException>(() => RabbitTransport.Configure(Options(false),
            Route(login: _ => ("reader", "")), false));
    }
}
