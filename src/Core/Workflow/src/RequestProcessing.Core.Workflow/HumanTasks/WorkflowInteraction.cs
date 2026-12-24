using System.Text;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.HumanTasks;

/// <summary>Restricts one task session to the live host identity and original human decision.</summary>
/// <param name="authority">Trusted per-call authentication source.</param>
/// <param name="session">Host-installed task session.</param>
public sealed class WorkflowInteraction(IIngressAuthority authority, InteractionSession session)
{
    /// <summary>Observes available actions without reserving the task.</summary>
    /// <param name="cancellationToken">Cancels pending observation.</param>
    /// <returns>An in-process view bound to this reviewer, or null when nothing is actionable.</returns>
    public Task<InteractionView?> ViewAsync(CancellationToken cancellationToken = default) =>
        RunAsync(async (identity, actor) =>
        {
            var view = await session.ViewAsync(actor, cancellationToken);
            return view == null ? null : new InteractionView(view.Run, view.TaskKey, view.Visit, view.Activation,
                view.Assignment, view.OwnerRevision, view.Actions)
            {
                Binding = (session.Id, identity)
            };
        }, cancellationToken);

    /// <summary>Submits one choice against its original authenticated observation.</summary>
    /// <param name="decision">Stable attempt, offered action and bounded command input.</param>
    /// <param name="cancellationToken">Cancels before submission or during observation.</param>
    /// <returns>Original disposition, conflict, denial or unresolved uncertainty.</returns>
    public Task<InteractionReceipt> DecideAsync(InteractionDecision decision, CancellationToken cancellationToken = default) =>
        RunAsync(async (identity, actor) =>
        {
            if (decision?.View == null || decision.View.Binding != (session.Id, identity))
            {
                throw new ReleaseFailure("admission-forbidden");
            }
            CheckId(decision.AttemptId);
            if (!IngressMetadata.ValidId(decision.Action) || decision.Input == null ||
                WorkflowDataCodec.StringLength(decision.Input, "/input") == 0 || string.IsNullOrWhiteSpace(decision.Input) ||
                decision.Input.EnumerateRunes().Count() > session.MaximumInputScalars)
            {
                throw new ReleaseFailure("invalid-ingress");
            }
            if (!decision.View.Actions.Contains(decision.Action))
            {
                throw new ReleaseFailure("admission-forbidden");
            }
            return Receipt(decision.AttemptId, await session.DecideAsync(actor, decision, cancellationToken));
        }, cancellationToken);

    /// <summary>Reads a known disposition without contacting the decision owner.</summary>
    /// <param name="attemptId">Original decision key.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Authorized receipt or null for absent or inaccessible attempts.</returns>
    public Task<InteractionReceipt?> LookupAsync(string attemptId, CancellationToken cancellationToken = default) =>
        RunAsync(async (_, actor) =>
        {
            CheckId(attemptId);
            var status = await session.ReceiptAsync(actor, attemptId, false, cancellationToken);
            return status == null ? null : Receipt(attemptId, status);
        }, cancellationToken);

    /// <summary>Checks the original owner's evidence without issuing another decision.</summary>
    /// <param name="attemptId">Original decision key.</param>
    /// <param name="cancellationToken">Cancels observation without authorizing a resend.</param>
    /// <returns>Verified disposition, uncertainty or denial.</returns>
    public Task<InteractionReceipt> ReconcileAsync(string attemptId, CancellationToken cancellationToken = default) =>
        RunAsync(async (_, actor) =>
        {
            CheckId(attemptId);
            var status = await session.ReceiptAsync(actor, attemptId, true, cancellationToken);
            return Receipt(attemptId, status ?? "denied");
        }, cancellationToken);

    private Task<T> RunAsync<T>(Func<IngressIdentity, Func<string>, Task<T>> work, CancellationToken token) =>
        IngressDiagnostics.RunAsync("Interaction", null, async () =>
        {
            var identity = new IngressSession(authority, session.Scopes, null).Identity;
            string Actor() => identity.Owner == session.Owner && authority.Authenticate() == identity
                ? identity.Actor : throw new ReleaseFailure("admission-forbidden");

            _ = Actor();
            var result = await work(identity, Actor);
            _ = Actor();
            return result;
        }, token);

    private static void CheckId(string id)
    {
        if (!IngressMetadata.ValidId(id))
        {
            throw new ReleaseFailure("invalid-ingress");
        }
    }

    private static InteractionReceipt Receipt(string id, string status) =>
        status is "applied" or "refused" or "cancelled" or "uncertain" or "reserved" or "conflict" or "denied"
            ? new(id, status) : throw new ReleaseFailure("ingress-unavailable");
}
