using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Admissions;

/// <summary>Coordinates authorized retries and new purposes without starting a provider.</summary>
/// <param name="authority">Host authority for every lookup and new purpose.</param>
/// <param name="store">Single atomic admission directory.</param>
/// <param name="reader">Historical reader for the same directory.</param>
/// <param name="route">Trusted route factory on the same catalog.</param>
/// <param name="policy">Independent authority for membership and deployment compatibility.</param>
/// <param name="resolver">Optional trusted replacement for exact family resolution.</param>
public sealed class DurableCaseAdmission(IAdmissionAuthority authority, ICaseAdmissionStore store, IAdmissionReader reader,
    Func<ReleaseRouteKey, DurableReleaseRoute> route, IPlacementPolicy policy, IPlacementResolver? resolver = null)
{
    private readonly IPlacementResolver placement = resolver ?? new DefaultPlacementResolver(policy);

    private static ReleaseFailure Forbidden() => new("admission-forbidden");

    private static AdmissionAccess Require(AdmissionAccess grant, CaseIdentity? identity, AdmissionAction action,
        IngressSession? session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (grant is null)
        {
            throw Forbidden();
        }
        grant.Verify(identity, action);
        session?.Check(grant);
        token.ThrowIfCancellationRequested();
        return grant;
    }

    /// <summary>Locates an original admission by stable business identity even if the route has since closed.</summary>
    /// <param name="identity">Case coordinates to authorize.</param>
    /// <param name="purpose">Requested purpose within this case.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>Verified evidence or null when the authorized purpose is absent.</returns>
    public Task<AdmissionRecord?> FindAsync(CaseIdentity identity, string purpose, CancellationToken cancellationToken = default) =>
        ReadCaseAsync(identity, purpose, null, cancellationToken);

    /// <summary>Checks the exact case grant both before the query and before returning its evidence.</summary>
    /// <param name="identity">Bound case locator.</param>
    /// <param name="purpose">Purpose being inspected.</param>
    /// <param name="session">Authenticated ingress for an external request.</param>
    /// <param name="token">Cancels the query and disclosure.</param>
    /// <returns>Visible evidence or null for absence.</returns>
    internal async Task<AdmissionRecord?> ReadCaseAsync(CaseIdentity identity, string purpose,
        IngressSession? session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(identity);
        ReleaseScope.Coordinate(purpose);
        AdmissionAccess Grant() => Require(authority.AuthorizeCaseRead(identity, purpose), identity,
            AdmissionAction.ReadCase, session, token);
        var grant = Grant();
        var record = await reader.FindAsync(grant, identity, purpose, token);
        token.ThrowIfCancellationRequested();
        if (Grant() != grant || record != null && (record.Identity != identity || record.Purpose != purpose))
        {
            throw Forbidden();
        }
        return record;
    }

    /// <summary>Uses the authorized public run locator without invoking the resolver.</summary>
    /// <param name="runId">Original public ID.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>Verified evidence or null outside the visible set.</returns>
    public Task<AdmissionRecord?> FindAsync(Guid runId, CancellationToken cancellationToken = default)
        => ReadRunAsync(runId, null, cancellationToken);

    /// <summary>Checks the run grant without trusting the returned record's locator.</summary>
    /// <param name="runId">Requested public run.</param>
    /// <param name="session">Authenticated ingress for an external request.</param>
    /// <param name="token">Cancels the query and disclosure.</param>
    /// <returns>The matching record or null outside the visible set.</returns>
    internal async Task<AdmissionRecord?> ReadRunAsync(Guid runId, IngressSession? session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (runId == Guid.Empty)
        {
            throw Forbidden();
        }
        AdmissionAccess Grant() => Require(authority.AuthorizeRun(runId), null, AdmissionAction.ReadRun, session, token);
        var grant = Grant();
        var record = await reader.FindAsync(grant, runId, token);
        token.ThrowIfCancellationRequested();
        if (Grant() != grant)
        {
            throw Forbidden();
        }
        return record != null && record.Receipt.RunId == runId && record.Identity.Scope == grant.Scope &&
            record.Identity.Owner == grant.Owner &&
            (grant.SubjectNamespace == null || record.Identity.SubjectNamespace == grant.SubjectNamespace) &&
            (session == null || record.Identity.SubjectNamespace == session.Identity.SubjectNamespace) ? record : null;
    }

    /// <summary>Accepts one purpose or recovers its authorized receipt. Reconcile uncertainty with the same command.</summary>
    /// <param name="command">Stable subject, purpose, command and canonical input.</param>
    /// <param name="cancellationToken">Cancels inspection and uncommitted work.</param>
    /// <returns>The original committed receipt without an execution milestone.</returns>
    public Task<AdmissionReceipt> AdmitAsync(AdmissionCommand command, CancellationToken cancellationToken = default) =>
        SubmitAsync(command, null, cancellationToken);

    /// <summary>Rechecks a submission without permitting any caller to replace the initial origin.</summary>
    /// <param name="command">Validated intent.</param>
    /// <param name="session">Verified host metadata or null for a direct typed call.</param>
    /// <param name="cancellationToken">Cancels remaining work, with reconciliation required after uncertain commit.</param>
    /// <returns>Only the committed receipt.</returns>
    internal async Task<AdmissionReceipt> SubmitAsync(AdmissionCommand command, IngressSession? session,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        StartOrigin? origin = null;
        AdmissionAccess Reauthorize()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var grant = Require(authority.AuthorizeSubmit(command.Identity, command.Purpose), command.Identity,
                AdmissionAction.Submit, session, cancellationToken);
            origin ??= new StartOrigin(grant, session?.Correlation, session?.Identity.Cause);
            return origin.Submitter == grant ? grant : throw Forbidden();
        }
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var access = Reauthorize();
            var found = await LookupAsync(access, command, cancellationToken);
            Reauthorize();
            if (found.Receipt != null)
            {
                return found.Receipt;
            }
            try
            {
                var candidate = await PrepareAsync(origin!, command, found.Binding, cancellationToken);
                var receipt = await store.CommitAsync(Reauthorize(), command, candidate, cancellationToken);
                Reauthorize();
                return receipt;
            }
            catch (ReleaseFailure failure) when (failure.Code is not ("admission-forbidden" or "command-conflict"
                or "reconciliation-required" or "corrupt-admission"))
            {
                var latest = await LookupAsync(Reauthorize(), command, cancellationToken);
                Reauthorize();
                if (latest.Receipt != null)
                {
                    return latest.Receipt;
                }
                if (failure.Code is "commit-uncertain" or "storage-unavailable")
                {
                    throw new ReleaseFailure("commit-uncertain");
                }
                if (latest.Binding == found.Binding && failure.Code is not ("stale-case" or "stale-selection" or "stale-placement"))
                {
                    throw;
                }
            }
        }
        throw new ReleaseFailure("admission-contended");
    }

    private async Task<AdmissionLookup> LookupAsync(AdmissionAccess access, AdmissionCommand command, CancellationToken token)
    {
        try
        {
            return await store.LookupAsync(access, command, token);
        }
        catch (ReleaseFailure failure) when (failure.Code == "storage-unavailable")
        {
            throw new ReleaseFailure("commit-uncertain");
        }
    }

    private async Task<AdmissionCandidate> PrepareAsync(StartOrigin origin, AdmissionCommand command,
        PlacementDecision? binding, CancellationToken token)
    {
        var access = origin.Submitter;
        var rule = authority.Select(command);
        var key = new ReleaseRouteKey(access.Scope, rule.Coordinate, command.Purpose, rule.Variant);
        var selected = await route(key).CurrentAsync(cancellationToken: token);
        token.ThrowIfCancellationRequested();
        var request = new PlacementRequest(access.Scope, selected.Metadata.Deployment.Target.Id, access.Tenant, rule.Workload);
        PlacementDecision decision;
        try
        {
            decision = binding ?? await placement.ResolveNewCaseAsync(request, token);
        }
        catch (Exception error) when (error is IOException or TimeoutException)
        {
            throw new ReleaseFailure("placement-unavailable");
        }
        if (decision is not { Placement: not null, PolicyRevision: > 0 })
        {
            throw new ReleaseFailure("placement-unavailable");
        }
        token.ThrowIfCancellationRequested();
        var permission = await policy.CheckAsync(request, decision.Placement, selected.Metadata.Digest, binding != null, token);
        return new(rule, selected, decision, binding != null, permission, origin);
    }
}
