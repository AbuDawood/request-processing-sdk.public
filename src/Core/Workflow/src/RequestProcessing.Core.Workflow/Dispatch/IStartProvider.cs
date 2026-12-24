using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Dispatch;

/// <summary>Identifies the checked service-free start independently of its current worker lease.</summary>
/// <param name="RunId">Admitted public run.</param>
/// <param name="Reference">Stable scoped reference shared by creation and later observations.</param>
/// <param name="Deployment">Installed deployment matching the admission.</param>
/// <param name="Plan">Verified historical release graph.</param>
/// <param name="InputDigest">Digest of the verified canonical Start input.</param>
/// <param name="Context">Original start occurrence and correlation.</param>
/// <param name="DeliveryId">Fresh opaque identifier for this worker attempt.</param>
public sealed record StartRequest(Guid RunId, string Reference, DeploymentPin Deployment, WorkflowPlan Plan,
    string InputDigest, StartContext Context, Guid DeliveryId)
{
    /// <summary>Gets the verified original placement for a host with installed resource bindings.</summary>
    public PlacementOrigin? Origin
    {
        get; init;
    }
}

/// <summary>Describes the unique committed initial wait without exposing private provider identifiers.</summary>
/// <param name="Reference">Original scoped authorization reference.</param>
/// <param name="State">Authored name of the initial state.</param>
/// <param name="VisitId">Stable public occurrence of the first visit.</param>
/// <param name="EvidenceDigest">Lowercase SHA-256 of the verified checkpoint evidence.</param>
public sealed record StartConfirmation(string Reference, string State, string VisitId, string EvidenceDigest)
{
    /// <summary>Checks the authorized reference and portable shape of the private provider's evidence.</summary>
    /// <param name="expectedReference">Reference computed independently from the historical admission.</param>
    /// <exception cref="ReleaseFailure">The checkpoint cannot identify this start.</exception>
    public void Verify(string expectedReference)
    {
        if (Reference != expectedReference || Reference is not { Length: 32 } || !Reference.All(char.IsAsciiHexDigitLower)
            || State is not { Length: > 0 and <= 80 } || !char.IsAsciiLetter(State[0]) || !State.All(Allowed)
            || VisitId is not { Length: > 0 and <= 128 } || !char.IsAsciiLetterOrDigit(VisitId[0]) || !VisitId.All(Allowed)
            || EvidenceDigest is not { Length: 64 } || !EvidenceDigest.All(char.IsAsciiHexDigitLower))
        {
            throw new ReleaseFailure("invalid-confirmation");
        }
    }

    private static bool Allowed(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';
}

/// <summary>Separates installation checks, a single authorized start and read-only recovery.</summary>
public interface IStartProvider
{
    /// <summary>Checks the exact executable and registration without creating a run.</summary>
    /// <param name="request">Verified historical deployment and start identity.</param>
    /// <param name="cancellationToken">Cancels pending checks.</param>
    /// <returns>Completion only if the installation can serve this request.</returns>
    Task PrepareAsync(StartRequest request, CancellationToken cancellationToken);

    /// <summary>Requests one creation after a newly committed authorization.</summary>
    /// <param name="request">Prepared request with the committed reference.</param>
    /// <param name="cancellationToken">Cancels pending work without retracting a transmitted start.</param>
    /// <returns>Completion of submission. Only observation can establish a committed visit.</returns>
    Task StartAsync(StartRequest request, CancellationToken cancellationToken);

    /// <summary>Reads a committed wait without starting or advancing the instance. Conflicting matches must fail.</summary>
    /// <param name="request">Original scoped reference and deployment to reconcile.</param>
    /// <param name="cancellationToken">Cancels pending reads.</param>
    /// <returns>One verified first visit, or null if no committed visit is visible.</returns>
    Task<StartConfirmation?> ObserveAsync(StartRequest request, CancellationToken cancellationToken);
}
