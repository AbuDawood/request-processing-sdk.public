using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Signals;

/// <summary>Identifies the reserved terminal fact and its exact live source wait.</summary>
/// <param name="RunId">Original admitted public run.</param>
/// <param name="Reference">Stable provider lookup reference from start authorization.</param>
/// <param name="Deployment">Exact installed deployment.</param>
/// <param name="Ordinal">Durable acceptance order within the run.</param>
/// <param name="VisitId">Confirmed public source occurrence.</param>
/// <param name="State">Authored source state.</param>
/// <param name="Signal">Authorized transition name.</param>
/// <param name="Operation">Original protected operation.</param>
/// <param name="Correlation">Stable historical correlation.</param>
/// <param name="Cause">First accepted message causing this delivery.</param>
/// <param name="DeliveryId">Unique diagnostic identity for this attempt.</param>
/// <param name="InputDigest">Digest of the selected semantic fact, independent of this delivery.</param>
public sealed record SignalRequest(Guid RunId, string Reference, DeploymentPin Deployment, long Ordinal,
    string VisitId, string State, string Signal, string Operation, string Correlation, string? Cause,
    Guid DeliveryId, string InputDigest)
{
    /// <summary>Gets the verified original placement for a host with installed resource bindings.</summary>
    public PlacementOrigin? Origin
    {
        get; init;
    }

    /// <summary>Gets the original occurrence used to verify the selected provider reference at delivery.</summary>
    public Guid StartOccurrence
    {
        get; init;
    }
}

/// <summary>Records one verified source, application and consecutive successor from the pinned provider.</summary>
/// <param name="Reference">Original provider lookup reference.</param>
/// <param name="Ordinal">Reserved input ordinal.</param>
/// <param name="VisitId">Original public visit that consumed the signal.</param>
/// <param name="Signal">Signal recorded on the committed predecessor.</param>
/// <param name="NextVisitId">Distinct successor occurrence.</param>
/// <param name="NextState">Authored successor state.</param>
/// <param name="Completed">Whether this checkpoint established terminal completion.</param>
/// <param name="EvidenceDigest">Lowercase SHA-256 of verified provider evidence.</param>
/// <param name="InputDigest">Reserved fact identified in the checkpoint.</param>
public sealed record SignalCheckpoint(string Reference, long Ordinal, string VisitId, string Signal,
    string NextVisitId, string NextState, bool Completed, string EvidenceDigest, string InputDigest)
{
    /// <summary>Checks portable proof identities before the pinned graph verifies the transition.</summary>
    /// <param name="request">Original reservation independently restored by the caller.</param>
    /// <exception cref="ReleaseFailure">The checkpoint does not prove this selected input and visit.</exception>
    public void Verify(SignalRequest request)
    {
        if (Reference != request.Reference || !SignalWaitSpec.Hex(Reference, 32) || Ordinal <= 0 ||
            Ordinal != request.Ordinal || VisitId != request.VisitId || !SignalWaitSpec.Hex(VisitId) ||
            Signal != request.Signal || NextVisitId == VisitId || !SignalWaitSpec.Hex(NextVisitId) ||
            string.IsNullOrWhiteSpace(NextState) || InputDigest != request.InputDigest ||
            !SignalWaitSpec.Hex(InputDigest) || !SignalWaitSpec.Hex(EvidenceDigest))
        {
            throw new ReleaseFailure("invalid-checkpoint");
        }
    }
}

/// <summary>Observes a pinned selection before any wake and after the provider has had a chance to advance.</summary>
public interface ISignalProvider
{
    /// <summary>Reads committed progress without advancing. Ambiguous or conflicting evidence must fail closed.</summary>
    /// <param name="request">The one reserved visit and fact.</param>
    /// <param name="cancellationToken">Cancels pending inspection.</param>
    /// <returns>The committed successor, or null only for a live wait or its matching pending event.</returns>
    Task<SignalCheckpoint?> ObserveAsync(SignalRequest request, CancellationToken cancellationToken);

    /// <summary>Revalidates the wait and processes its matching event, creating it only on verified absence.</summary>
    /// <param name="request">Exact selected input to deliver or recover.</param>
    /// <param name="cancellationToken">Cancels work without retracting a persisted event.</param>
    /// <returns>Completion of the wake attempt. Observation must still verify the successor.</returns>
    Task WakeAsync(SignalRequest request, CancellationToken cancellationToken);
}
