using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Placement;

/// <summary>Requires one exact approved mapping. Qualifiers are never discarded.</summary>
/// <param name="policy">Authoritative logical policy for the host.</param>
public sealed class DefaultPlacementResolver(IPlacementPolicy policy) : IPlacementResolver
{
    /// <summary>Resolves one definition family or refuses an absent, ambiguous or unverifiable policy.</summary>
    /// <param name="request">Trusted environment, scope, family and optional qualifiers.</param>
    /// <param name="cancellationToken">Cancels the policy read.</param>
    /// <returns>The sole verified match for the supplied shape.</returns>
    public async Task<PlacementDecision> ResolveNewCaseAsync(PlacementRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var matches = await policy.MatchesAsync(request, cancellationToken);
        return Select(matches);
    }

    /// <summary>Applies the same cardinality and revision checks during preflight and at commit.</summary>
    /// <param name="matches">Exact authoritative matches for a single request.</param>
    /// <returns>The unique placement with positive revision or a policy failure.</returns>
    public static PlacementDecision Select(IReadOnlyList<PlacementDecision> matches) => matches switch
    {
        [] => throw new ReleaseFailure("placement-unmapped"),
        [{ Placement: not null, PolicyRevision: > 0 } decision] => decision,
        [_] => throw new ReleaseFailure("placement-unavailable"),
        _ => throw new ReleaseFailure("placement-ambiguous")
    };
}
