using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Admissions;

/// <summary>Describes only the verified decisions needed for a conditional new admission.</summary>
/// <param name="Rule">Current authorized route decision.</param>
/// <param name="Selection">Verified activation from the owning catalog.</param>
/// <param name="Binding">Proposed mapping or inherited binding.</param>
/// <param name="WasBound">True when the case was already known at inspection.</param>
/// <param name="Eligibility">Exact registration and membership revisions.</param>
/// <param name="Origin">Verified start provenance for the winning submission only, independent of intent equality.</param>
public sealed record AdmissionCandidate(AdmissionRoute Rule, ConfiguredSelection Selection,
    PlacementDecision Binding, bool WasBound, PlacementEligibility Eligibility, StartOrigin Origin);

/// <summary>Reports the case and purpose found before any current policy lookup.</summary>
/// <param name="Binding">Historical binding or null when no case exists.</param>
/// <param name="Receipt">Equivalent admitted purpose or null for new work.</param>
public sealed record AdmissionLookup(PlacementDecision? Binding, AdmissionReceipt? Receipt);

/// <summary>Commits a single case decision under local guards or recovers an equivalent original.</summary>
public interface ICaseAdmissionStore
{
    /// <summary>Reconciles command and purpose first, recording an equivalent new alias only when both agree.</summary>
    /// <param name="access">Fresh submit grant, including before committing a new alias.</param>
    /// <param name="command">Immutable submission with stable retry key.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>Existing authorized evidence including any concurrent winner.</returns>
    Task<AdmissionLookup> LookupAsync(AdmissionAccess access, AdmissionCommand command, CancellationToken cancellationToken);

    /// <summary>Rechecks identities, permissions and preflight through the atomic admission commit.</summary>
    /// <param name="access">Host authorization pinned to its own revision.</param>
    /// <param name="command">Authorized submission.</param>
    /// <param name="candidate">Decisions to guard in the owning transaction.</param>
    /// <param name="cancellationToken">Cancels before commit.</param>
    /// <returns>The committed receipt or a classified refusal or uncertain outcome.</returns>
    Task<AdmissionReceipt> CommitAsync(AdmissionAccess access, AdmissionCommand command,
        AdmissionCandidate candidate, CancellationToken cancellationToken);
}

/// <summary>Retrieves authorized immutable evidence without consulting new-case policy.</summary>
public interface IAdmissionReader
{
    /// <summary>Looks up one case purpose within the authorized scope.</summary>
    /// <param name="access">Live grant for this exact evidence locator.</param>
    /// <param name="identity">Stable subject coordinates.</param>
    /// <param name="purpose">Unique purpose on this case.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The complete record or null if absent.</returns>
    Task<AdmissionRecord?> FindAsync(AdmissionAccess access, CaseIdentity identity, string purpose, CancellationToken cancellationToken);

    /// <summary>Locates a public run from the directory without scanning destinations.</summary>
    /// <param name="access">Live operational grant.</param>
    /// <param name="runId">Public run to locate.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The complete record or null if absent from the authorized scope.</returns>
    Task<AdmissionRecord?> FindAsync(AdmissionAccess access, Guid runId, CancellationToken cancellationToken);
}
