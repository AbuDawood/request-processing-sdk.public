using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Placement;
using RequestProcessing.Core.Workflow.SqlServer.Releases;

namespace RequestProcessing.Core.Workflow.SqlServer.Admissions;

/// <summary>Guards host decisions and exact placement on the caller's serializable directory transaction.</summary>
internal static class AdmissionGuards
{
    /// <summary>Locks the current permission revision before consulting any case or receipt.</summary>
    /// <param name="db">Open catalog transaction.</param>
    /// <param name="access">Authenticated scope and identities.</param>
    /// <param name="token">Cancels uncommitted work.</param>
    /// <returns>The matching authority record with independent route rule revision.</returns>
    internal static async Task<AdmissionAuthority> AuthorizeAsync(ReleaseCatalogDbContext db, AdmissionAccess access,
        CancellationToken token)
    {
        var scope = SqlReleaseStore.Address(access.Scope);
        var row = await db.Set<AdmissionAuthority>().FindAsync([scope, access.Owner, access.Actor, access.Producer], token);
        if (row == null || row.PermissionRevision != access.PermissionRevision || row.Tenant != (access.Tenant ?? ""))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        return row;
    }

    /// <summary>Rechecks the exact preflight decisions and retains shared protection until commit.</summary>
    /// <param name="db">The caller's local serializable transaction.</param>
    /// <param name="permission">Already protected permission and selection revisions.</param>
    /// <param name="submission">Original authorized command.</param>
    /// <param name="candidate">Verified deployment and proposed or inherited binding.</param>
    /// <param name="current">Binding now present in the directory, if any.</param>
    /// <param name="token">Cancels before commit.</param>
    /// <param name="localEntry">Installed descriptor and executable for a local operation, when selected.</param>
    /// <param name="timed">Trusted task installation including admission authorities.</param>
    /// <returns>Completion once every applicable local decision is protected.</returns>
    internal static async Task CheckAsync(ReleaseCatalogDbContext db, AdmissionAuthority permission,
        AdmissionCommand submission, AdmissionCandidate candidate, PlacementDecision? current, CancellationToken token,
        LocalEntryProfile? localEntry, VerifiedTimedPlan? timed)
    {
        if (candidate.WasBound != (current != null) || current != null && current != candidate.Binding)
        {
            throw new ReleaseFailure("stale-case");
        }
        var rule = candidate.Rule;
        if (permission.RuleRevision != rule.Revision)
        {
            throw new ReleaseFailure("stale-selection");
        }
        var scope = submission.Identity.Scope;
        var route = new ReleaseRouteKey(scope, rule.Coordinate, submission.Purpose, rule.Variant);
        var selected = await SqlRouteSelectionStore.GuardAsync(db, route, null, candidate.Selection.Guard, token, localEntry, timed);
        await SqlReleaseAuthoring.DemandAvailableAsync(db, SqlReleaseStore.Address(scope), selected.Metadata.Deployment.Target, token);
        if (selected.Metadata.IsTimed
            ? submission.Identity.Owner != timed?.Owner || permission.Producer != timed?.Producer
            : selected.Metadata.Manifest.Slots.Count != 0 && submission.Identity.Owner != localEntry?.Descriptor.Evidence.Authority.Id)
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        var request = new PlacementRequest(scope, selected.Metadata.Deployment.Target.Id,
            permission.Tenant.Length == 0 ? null : permission.Tenant, rule.Workload);
        if (current == null)
        {
            var mappings = await SqlPlacementReader.MatchesAsync(db, request, token);
            if (DefaultPlacementResolver.Select(mappings) != candidate.Binding)
            {
                throw new ReleaseFailure("stale-placement");
            }
        }
        var eligibility = await SqlPlacementReader.CheckAsync(db, request, candidate.Binding.Placement,
            selected.Metadata.Digest, current != null, token);
        if (eligibility != candidate.Eligibility)
        {
            throw new ReleaseFailure("stale-placement");
        }
    }
}
