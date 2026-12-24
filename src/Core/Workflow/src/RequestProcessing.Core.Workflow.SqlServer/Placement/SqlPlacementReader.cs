using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Releases;

namespace RequestProcessing.Core.Workflow.SqlServer.Placement;

/// <summary>Reads exact deployment-owned policy rows on the same allocation as admission.</summary>
/// <param name="registration">Validated catalog connection factory.</param>
internal sealed class SqlPlacementReader(ReleaseCatalogRegistration registration) : IPlacementPolicy
{
    /// <summary>Inspects only mappings matching every trusted qualifier.</summary>
    /// <param name="request">Exact authorized shape.</param>
    /// <param name="cancellationToken">Cancels the preflight lookup.</param>
    /// <returns>Up to two matching logical decisions.</returns>
    public Task<IReadOnlyList<PlacementDecision>> MatchesAsync(PlacementRequest request, CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync(db => MatchesAsync(db, request, cancellationToken), cancellationToken);

    /// <summary>Checks deployment eligibility without opening a destination.</summary>
    /// <param name="request">Authorized definition and qualifiers.</param>
    /// <param name="placement">Required scoped pair.</param>
    /// <param name="configurationDigest">Exact A4a deployment fingerprint.</param>
    /// <param name="bound">True when existing-case lifecycle eligibility applies.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The lifecycle and membership revisions observed together.</returns>
    public Task<PlacementEligibility> CheckAsync(PlacementRequest request, PlacementRef placement, string configurationDigest,
        bool bound, CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync(db => CheckAsync(db, request, placement, configurationDigest, bound, cancellationToken),
            cancellationToken);

    /// <summary>Reads and protects the qualified mapping range on the caller's transaction.</summary>
    /// <param name="db">Caller-owned catalog unit of work.</param>
    /// <param name="request">Trusted lookup shape.</param>
    /// <param name="token">Cancels pending queries.</param>
    /// <returns>Candidate rows without a less qualified fallback.</returns>
    internal static async Task<IReadOnlyList<PlacementDecision>> MatchesAsync(ReleaseCatalogDbContext db,
        PlacementRequest request, CancellationToken token)
    {
        var scope = SqlReleaseStore.Address(request.Scope);
        var tenant = request.Tenant ?? "";
        var workload = request.Workload ?? "";
        var matches = await db.Set<PlacementMapping>().AsNoTracking().Where(x => x.ScopeId == scope &&
            x.DefinitionId == request.DefinitionId && x.Tenant == tenant && x.Workload == workload)
            .Take(2).ToListAsync(token);
        return matches.Select(x => new PlacementDecision(new(x.GroupId, x.Generation), x.PolicyRevision)).ToArray();
    }

    /// <summary>Protects lifecycle and deployment membership independently of new-case policy.</summary>
    /// <param name="db">Caller-owned catalog transaction.</param>
    /// <param name="request">Trusted member coordinates.</param>
    /// <param name="pair">Registered group to check in this scope.</param>
    /// <param name="digest">Fingerprint of the exact deployment including its release family.</param>
    /// <param name="bound">Allows draining only for a committed binding.</param>
    /// <param name="token">Cancels pending queries.</param>
    /// <returns>Positive versions of both independently checked decisions.</returns>
    internal static async Task<PlacementEligibility> CheckAsync(ReleaseCatalogDbContext db, PlacementRequest request,
        PlacementRef pair, string digest, bool bound, CancellationToken token)
    {
        var scope = SqlReleaseStore.Address(request.Scope);
        var group = await db.Set<GroupGeneration>().FindAsync([scope, pair.GroupId, pair.Generation], token)
            ?? throw new ReleaseFailure("placement-forbidden");
        if (group.State != "Active" && !(bound && group.State == "Draining"))
        {
            throw new ReleaseFailure("placement-unavailable");
        }
        var membership = await db.Set<GroupEligibility>().FindAsync([scope, pair.GroupId, pair.Generation,
            request.Tenant ?? "", request.Workload ?? "", digest], token);
        if (membership?.Allowed != true)
        {
            throw new ReleaseFailure("placement-incompatible");
        }
        return new(group.Revision, membership.Revision);
    }
}
