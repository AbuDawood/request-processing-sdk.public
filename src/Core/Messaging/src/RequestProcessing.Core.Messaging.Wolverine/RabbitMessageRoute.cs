using System.Security.Cryptography;
using System.Text;
using Wolverine.RabbitMQ;

namespace RequestProcessing.Core.Messaging.Wolverine;

/// <summary>Fixes one externally provisioned RabbitMQ destination independently of rotating credentials.</summary>
public sealed class RabbitMessageRoute
{
    private readonly Func<bool, (string User, string Password)> credentials;

    /// <summary>Registers an installed durable queue on the default direct exchange of a dedicated virtual host.</summary>
    /// <param name="host">Lowercase broker DNS name or IPv4 address, without a scheme or credentials.</param>
    /// <param name="port">Explicit broker port.</param>
    /// <param name="tls">Require authenticated TLS. Plain connections are restricted to localhost or 127.0.0.1.</param>
    /// <param name="virtualHost">Isolated virtual host for this route.</param>
    /// <param name="queueName">Preinstalled durable queue for this sender and listener.</param>
    /// <param name="credentials">Obtains the current sender login for true and listener login for false at startup.</param>
    /// <param name="sender">Optional host configuration that must select a durable outbox.</param>
    /// <param name="listener">Optional host configuration that must select a durable inbox.</param>
    public RabbitMessageRoute(string host, int port, bool tls, string virtualHost, string queueName,
        Func<bool, (string User, string Password)> credentials, Action<RabbitMqSubscriberConfiguration>? sender = null,
        Action<RabbitMqListenerConfiguration>? listener = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (host is not { Length: > 0 and <= 253 } || port is < 1 or > 65535 ||
            !tls && host is not ("localhost" or "127.0.0.1") ||
            host.Split('.').Any(part => part.Length is 0 or > 63 || part[0] == '-' || part[^1] == '-' ||
                !part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')) ||
            !Resource(virtualHost) || !Resource(queueName) || queueName.StartsWith("amq.", StringComparison.Ordinal))
        {
            throw new ArgumentException("Expected a scoped RabbitMQ destination.");
        }
        Host = host;
        Port = port;
        Tls = tls;
        VirtualHost = virtualHost;
        QueueName = queueName;
        this.credentials = credentials;
        Sender = sender;
        Listener = listener;
    }

    private static bool Resource(string name) => name is { Length: >= 1 and <= 128 } &&
        char.IsAsciiLetterLower(name[0]) &&
        name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.');

    /// <summary>Approved broker name.</summary>
    internal string Host
    {
        get;
    }

    /// <summary>Explicit broker port.</summary>
    internal int Port
    {
        get;
    }

    /// <summary>Whether the connection requires authenticated TLS.</summary>
    internal bool Tls
    {
        get;
    }

    /// <summary>Isolated broker namespace.</summary>
    internal string VirtualHost
    {
        get;
    }

    /// <summary>Single preinstalled queue.</summary>
    internal string QueueName
    {
        get;
    }

    /// <summary>Host configuration for the selected publication endpoint.</summary>
    internal Action<RabbitMqSubscriberConfiguration>? Sender
    {
        get;
    }

    /// <summary>Host configuration for the selected listener endpoint.</summary>
    internal Action<RabbitMqListenerConfiguration>? Listener
    {
        get;
    }

    /// <summary>Binds both SQL stores to the route even though Wolverine queue URIs omit the broker.</summary>
    /// <param name="unit">Checked transaction owner.</param>
    /// <returns>Reserved SQL scope independent of host callbacks and secrets.</returns>
    internal string Scope(string unit)
    {
        var mode = Tls ? "tls" : "plain";
        var key = FormattableString.Invariant($"{Host}\n{Port}\n{mode}\n{VirtualHost}\n{QueueName}\n{unit}");
        return "rmq" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..28];
    }

    /// <summary>Obtains one role's credentials without exposing secret provider errors.</summary>
    /// <param name="producer">Whether this host owns the outbox.</param>
    /// <returns>Role-specific credentials for this connection factory.</returns>
    internal (string User, string Password) Login(bool producer)
    {
        try
        {
            var login = credentials(producer);
            if (!string.IsNullOrWhiteSpace(login.User) && !string.IsNullOrWhiteSpace(login.Password))
            {
                return login;
            }
        }
        catch (Exception)
        {
            // The secret provider's diagnostics can contain private connection material.
        }
        throw new InvalidOperationException("RabbitMQ login unavailable.");
    }
}
