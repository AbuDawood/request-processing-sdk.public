namespace RequestProcessing.Core.Workflow.Placement;

/// <summary>Proposes a logical group only when the directory has no case binding.</summary>
public interface IPlacementResolver
{
    /// <summary>Chooses an approved candidate or reports a refusal through ReleaseFailure. The directory rechecks the result.</summary>
    /// <param name="request">Trusted coordinates with their complete qualifier shape.</param>
    /// <param name="cancellationToken">Cancels preflight before admission.</param>
    /// <returns>The proposed pair and independently verifiable policy revision.</returns>
    Task<PlacementDecision> ResolveNewCaseAsync(PlacementRequest request, CancellationToken cancellationToken);
}

/// <summary>Reads the authoritative logical policy without exposing physical descriptors.</summary>
public interface IPlacementPolicy
{
    /// <summary>Loads enough exact matches to distinguish an absent, unique or ambiguous mapping.</summary>
    /// <param name="request">All coordinates including qualifier presence.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The scoped matches, capped at two.</returns>
    Task<IReadOnlyList<PlacementDecision>> MatchesAsync(PlacementRequest request, CancellationToken cancellationToken);

    /// <summary>Checks registration, lifecycle and exact deployment membership before the guarded write.</summary>
    /// <param name="request">Trusted definition and qualifiers for this purpose.</param>
    /// <param name="placement">Exact pair to validate.</param>
    /// <param name="configurationDigest">Fingerprint covering all scoped deployment pins.</param>
    /// <param name="bound">Whether this case may use a draining group.</param>
    /// <param name="cancellationToken">Cancels the eligibility check.</param>
    /// <returns>The independently guarded revisions or a refusal if this group cannot accept the work.</returns>
    Task<PlacementEligibility> CheckAsync(PlacementRequest request, PlacementRef placement,
        string configurationDigest, bool bound, CancellationToken cancellationToken);
}
