using System.Transactions;
using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Messaging.Wolverine;
using RequestProcessing.Core.Workflow.Events;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Telemetry;
using RequestProcessing.Core.Workflow.SqlServer.Events;

namespace RequestProcessing.Core.Workflow.SqlServer.Wolverine;

/// <summary>Hands verified publications to a registered SQL queue and commits independent consumer acceptance.</summary>
public static class SqlEventRelay
{
    /// <summary>Stages one event and its original recipient obligation in a single producer transaction.</summary>
    /// <param name="catalog">Source catalog registration for the sender's SQL identity.</param>
    /// <param name="subscription">Exact approved destination and generation.</param>
    /// <param name="authority">Current disclosure policy.</param>
    /// <param name="sender">Producer owning the selected SQL queue.</param>
    /// <param name="ct">Cancels before handoff commits.</param>
    /// <returns>Stable delivery ID or null if no pending work remains.</returns>
    public static async Task<Guid?> StageAsync(ReleaseCatalogRegistration catalog, WorkflowSubscription subscription,
        ISubscriptionAuthority authority, SqlMessageHost sender, CancellationToken ct = default)
    {
        VerifyRoute(subscription, sender?.Route);
        await using var connection = await sender!.OpenConnectionAsync(ct);
        WorkflowEvent? publication = null;
        var committed = await new SqlSubscriptionStore(catalog, authority).StageAsync(subscription, connection,
            async (transaction, id, fact, token) =>
            {
                var envelope = new DurableMessage(Contract(subscription), id, fact.CorrelationId, fact.CausationId,
                    WorkflowEventCodec.Encode(fact));
                await sender.Bind(transaction).StageAsync(envelope, token);
                _ = await sender.AuthorizeAsync(transaction, token);
                publication = fact;
            }, ct);
        if (publication != null && committed != null)
        {
            using var telemetry = WorkflowTelemetry.Begin("publish", correlation: publication.CorrelationId,
                cause: publication.CausationId, message: committed);
            telemetry?.Record("staged");
        }
        return committed;
    }

    /// <summary>Confirms the recipient and durable inbox receipt before returning to the transport listener.</summary>
    /// <param name="inbox">Recipient's own database and typed handler policy.</param>
    /// <param name="route">Host-installed listener route.</param>
    /// <param name="message">Application envelope detached from the transport identity.</param>
    /// <param name="ct">Cancels before durable acceptance.</param>
    /// <returns>The recorded receipt, duplicate or conflicting disposition.</returns>
    public static Task<string> ReceiveAsync(SqlEventInbox inbox, SqlMessageRoute route, DurableMessage message,
        CancellationToken ct = default)
    {
        VerifyRoute(inbox.Subscription, route);
        if (message == null || message.Contract != Contract(inbox.Subscription))
        {
            throw new ReleaseFailure("invalid-event-route");
        }
        var fact = WorkflowEventCodec.Decode(message.Body);
        if (message.Correlation != fact.CorrelationId || message.Cause != fact.CausationId)
        {
            throw new ReleaseFailure("invalid-event-route");
        }
        return ReceiveAsync();

        async Task<string> ReceiveAsync()
        {
            var result = await inbox.AcceptAsync(fact, ct);
            // A conflicting body cannot supply the original receipt's correlation or cause.
            using var telemetry = WorkflowTelemetry.Begin("receive",
                correlation: result == "conflict" ? null : fact.CorrelationId,
                cause: result == "conflict" ? null : fact.CausationId, message: message.Id);
            telemetry?.Record(result);
            return result;
        }
    }

    private static string Contract(WorkflowSubscription subscription) => "workflow.event." + subscription.Digest;

    private static void VerifyRoute(WorkflowSubscription subscription, SqlMessageRoute? route)
    {
        if (Transaction.Current != null || subscription == null || route == null ||
            route.Scope != subscription.Destination || route.Unit != "workflow.events")
        {
            throw new ReleaseFailure("invalid-event-route");
        }
    }
}
