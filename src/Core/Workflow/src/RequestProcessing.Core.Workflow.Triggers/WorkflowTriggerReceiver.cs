using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Messaging;

/// <summary>Admits authenticated messages through the same guarded Start boundary as interactive callers.</summary>
/// <typeparam name="T">Historical Start value for the installed route.</typeparam>
/// <param name="admission">Durable directory with its own live submission grants.</param>
/// <param name="authority">Authenticated receiving endpoint binding the verified message ID as cause in N format.</param>
/// <param name="scopes">Approved scope and tenant assignments for this endpoint.</param>
/// <param name="start">Pinned Start schema and reader.</param>
/// <param name="referralPurpose">Fixed purpose for admitted referrals.</param>
/// <param name="original">Trusted lookup of the original producer frame by authenticated identity and logical ID.
/// Resolve it from independent retained evidence, never from the current delivery. Return null for an unknown assignment.</param>
/// <param name="observe">Optional redacted local observation sink.</param>
public sealed class WorkflowTriggerReceiver<T>(DurableCaseAdmission admission, IIngressAuthority authority,
    IngressScopes scopes, WorkflowDataContract<T> start, string referralPurpose,
    Func<IngressIdentity, Guid, DurableMessage?> original, Action<IngressObservation>? observe = null)
{
    private readonly Func<IngressIdentity, Guid, DurableMessage?> _original = original ?? throw new ArgumentNullException(nameof(original));
    private readonly WorkflowDataContract<T> _start = TriggerProtocol.Reader(start);
    private readonly string _purpose = ReleaseScope.Coordinate(referralPurpose);

    /// <summary>Verifies the authenticated delivery and rechecks permission even when recovering a receipt.</summary>
    /// <remarks>The logical ID binds one producer frame. Across deliveries, the producer key and scoped intent govern admission.</remarks>
    /// <param name="message">Exact logical frame from the configured durable listener.</param>
    /// <param name="cancellationToken">Cancels the call. Reconcile uncertainty with the original key.</param>
    /// <returns>The first durable admission receipt for this authorized business intent.</returns>
    public Task<AdmissionReceipt> ReceiveAsync(DurableMessage message, CancellationToken cancellationToken = default) =>
        IngressDiagnostics.RunAsync("ReceiveTrigger", observe, () =>
        {
            ArgumentNullException.ThrowIfNull(message);
            if (message.Contract is not (TriggerProtocol.Start or TriggerProtocol.Referral) ||
                !IngressMetadata.ValidId(message.Correlation))
            {
                throw new ReleaseFailure("invalid-ingress");
            }
            var session = new IngressSession(authority, scopes, message.Correlation);
            if (session.Identity.Cause != message.Id.ToString("N") ||
                _original(session.Identity, message.Id) is not { } expected || expected.Id != message.Id)
            {
                throw new ReleaseFailure("admission-forbidden");
            }
            var (control, input) = TriggerProtocol.Read(message, expected, _start, _purpose);
            var ingress = new WorkflowIngress(admission, new Delivery(authority, session.Identity), scopes);
            return ingress.SubmitAsync(control, input, cancellationToken: cancellationToken);
        }, cancellationToken);

    private sealed class Delivery(IIngressAuthority source, IngressIdentity original) : IIngressAuthority
    {
        /// <summary>Refuses a changed principal or causal assignment during validation or recovery.</summary>
        /// <returns>The reauthenticated original endpoint identity.</returns>
        public IngressIdentity Authenticate() => source.Authenticate() == original
            ? original : throw new ReleaseFailure("admission-forbidden");

        /// <summary>Rechecks the live endpoint policy for the original correlation.</summary>
        /// <param name="identity">Pinned receiving principal.</param>
        /// <param name="correlation">Bounded logical correlation.</param>
        /// <returns>Whether the endpoint still permits propagation.</returns>
        public bool AcceptCorrelation(IngressIdentity identity, string correlation) => source.AcceptCorrelation(identity, correlation);
    }
}
