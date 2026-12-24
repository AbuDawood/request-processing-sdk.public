using Microsoft.Data.SqlClient;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Runtime.Routing;
using Wolverine.SqlServer.Transport;

namespace RequestProcessing.Core.Messaging.Wolverine;

/// <summary>Stages a durable envelope exclusively on an open sender-owned transaction.</summary>
/// <param name="host">Producer that issued the open SQL connection.</param>
/// <param name="transaction">Current transaction, committed or rolled back by the producer's caller.</param>
internal sealed class SqlMessageOutbox(SqlMessageHost host, SqlTransaction transaction) : IEnlistedOutbox
{
    /// <summary>Identifies the trusted transaction owner for this deployment.</summary>
    public string Unit => host.Route.Unit;

    /// <summary>Rejects local dispatch, multiple destinations and any sender bypassing the durable envelope store.</summary>
    /// <param name="runtime">Started producer runtime.</param>
    /// <param name="route">Only approved transport queue.</param>
    internal static void CheckRoute(IWolverineRuntime runtime, SqlMessageRoute route)
    {
        if (runtime.RoutingFor(typeof(DurableMessage)).Routes is not [MessageRoute target] ||
            target.IsLocal || target.Uri != route.Destination || !target.Sender.IsDurable ||
            target.Sender.Destination != route.Destination || target.Sender.Endpoint is not
            { SendsInline: false, Mode: EndpointMode.Durable } queue || queue.Uri != route.Destination ||
            (route.IsRabbit ? !RabbitTransport.Matches(queue, route, true) :
                queue is not SqlServerQueue sql || sql.Name != route.QueueName))
        {
            throw new InvalidOperationException("Expected one durable message destination.");
        }
    }

    /// <summary>Enlists in the owner's active SQL transaction and leaves committed delivery to a separate relay.</summary>
    /// <param name="message">Immutable business message with its own correlation and cause.</param>
    /// <param name="cancellationToken">Requests cancellation before or after staging. Roll back the owner on failure.</param>
    /// <returns>Completion after the provider has staged the envelope inside the open transaction.</returns>
    public async Task StageAsync(DurableMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var runtime = await host.AuthorizeAsync(transaction, cancellationToken);
        CheckRoute(runtime, host.Route);
        var context = new MessageContext(runtime);
        if (!context.TryFindMessageDatabase(out var database) || !ReferenceEquals(database, runtime.Storage) ||
            database.SchemaName != host.Route.ProducerSchema)
        {
            throw new InvalidOperationException("Incorrect SQL transaction binding.");
        }
        using var outbox = new DatabaseEnvelopeTransaction(database, transaction);
        await context.EnlistInOutboxAsync(outbox);
        cancellationToken.ThrowIfCancellationRequested();
        await context.SendAsync(message, new DeliveryOptions
        {
            CorrelationId = message.Correlation,
            CausationId = message.Cause
        });
        cancellationToken.ThrowIfCancellationRequested();
    }
}
