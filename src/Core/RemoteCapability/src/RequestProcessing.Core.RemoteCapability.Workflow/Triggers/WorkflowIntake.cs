using System.Text.Json;
using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Messaging;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.RemoteCapability.Workflow;

/// <summary>Accepts deliveries only through an enrolled application route with independent original evidence.</summary>
/// <typeparam name="T">Business value decoded with the pinned Start schema.</typeparam>
public sealed class WorkflowIntake<T>
{
    private readonly RemoteTrust _workflow;
    private readonly string _verifiedServer;
    private readonly RemoteGrant _grant;
    private readonly WorkflowDataContract<T> _start;
    private readonly string _purpose;
    private readonly bool _referral;
    private readonly DurableCaseAdmission _admission;
    private readonly IngressIdentity _identity;
    private readonly Func<Guid, CancellationToken, Task<DurableMessage?>> _original;

    /// <summary>Maps one verified producer route to a fixed Workflow identity and historical Start reader.</summary>
    /// <param name="workflow">Workflow-side enrollment for the producer.</param>
    /// <param name="verifiedServer">Server authenticated independently by the isolated transport installation.</param>
    /// <param name="grant">Exact application, service, operation and version assigned to this endpoint.</param>
    /// <param name="start">Installed Start reader.</param>
    /// <param name="purpose">Fixed business purpose of this trigger.</param>
    /// <param name="referral">True to accept only referrals, false to accept only explicit Starts.</param>
    /// <param name="admission">Durable Workflow directory with independent live authorization.</param>
    /// <param name="identity">Host-approved ingress identity without a message-specific cause.</param>
    /// <param name="original">Look up the original by message ID within the enrolled producer, application, service, operation and version.</param>
    public WorkflowIntake(RemoteTrust workflow, string verifiedServer, RemoteGrant grant, WorkflowDataContract<T> start,
        string purpose, bool referral, DurableCaseAdmission admission, IngressIdentity identity,
        Func<Guid, CancellationToken, Task<DurableMessage?>> original)
    {
        if (workflow?.Side != RemoteSide.Workflow || grant is not { ServiceId.Length: > 0, Direction: RemoteDirection.ToWorkflow, Scope: "publish" }
            || start?.Role != WorkflowDataRole.Start || identity is not { Cause: null, CauseScope: null }
            || identity.Scope.Environment != workflow.Environment)
        {
            throw new ArgumentException("Expected a scoped Workflow trigger installation.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedServer);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        _workflow = workflow;
        _verifiedServer = verifiedServer;
        _grant = grant;
        _start = start;
        _purpose = purpose;
        _referral = referral;
        _admission = admission ?? throw new ArgumentNullException(nameof(admission));
        _identity = identity;
        _original = original ?? throw new ArgumentNullException(nameof(original));
    }

    /// <summary>Rechecks producer authority before lookup and admission, including receipt replay.</summary>
    /// <param name="message">Logical frame from the approved listener.</param>
    /// <param name="cancellationToken">Bounds original retrieval and durable admission.</param>
    /// <returns>The original admission receipt, never a broker acknowledgement.</returns>
    public async Task<AdmissionReceipt> ReceiveAsync(DurableMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        _workflow.CheckPeer(_verifiedServer, _grant);
        var original = await _original(message.Id, cancellationToken);
        if (original == null || original.Id != message.Id || original.Contract != (_referral ? "workflow.referral@1" : "workflow.start@1"))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        if (!_referral)
        {
            using var frame = JsonDocument.Parse(original.Body, new JsonDocumentOptions { MaxDepth = 2 });
            if (frame.RootElement.GetProperty("purpose").GetString() != _purpose)
            {
                throw new ReleaseFailure("admission-forbidden");
            }
        }
        var caller = _identity with
        {
            Cause = original.Id.ToString("N"),
            CauseScope = _identity.Scope
        };
        var receiver = new WorkflowTriggerReceiver<T>(_admission, new Endpoint(this, caller, original.Correlation),
            new IngressScopes([(caller.Scope, caller.Tenant)]), _start, _purpose,
            (candidate, id) => candidate == caller && id == original.Id ? original : null);
        return await receiver.ReceiveAsync(message, cancellationToken);
    }

    private sealed class Endpoint(WorkflowIntake<T> owner, IngressIdentity caller, string correlation) : IIngressAuthority
    {
        /// <summary>Rechecks the original application grant at each admission guard.</summary>
        /// <returns>The independently installed identity bound to the original message.</returns>
        public IngressIdentity Authenticate()
        {
            owner._workflow.CheckPeer(owner._verifiedServer, owner._grant);
            return caller;
        }

        /// <summary>Restricts propagation to the verified original correlation.</summary>
        /// <param name="identity">Current ingress principal.</param>
        /// <param name="value">Incoming diagnostic correlation.</param>
        /// <returns>True only for the original peer and correlation.</returns>
        public bool AcceptCorrelation(IngressIdentity identity, string value) => identity == caller && value == correlation;
    }
}
