using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Ingress;

/// <summary>Identifies one authenticated caller independently of submitted data.</summary>
/// <param name="Scope">Host-selected environment and catalog.</param>
/// <param name="Owner">Authority responsible for the case.</param>
/// <param name="Actor">Single authenticated principal.</param>
/// <param name="Producer">Authenticated command or callback source.</param>
/// <param name="Revision">Live positive permission revision.</param>
/// <param name="Tenant">Optional host qualifier within the allowed scope.</param>
/// <param name="SubjectNamespace">Stable namespace supplied by the business owner.</param>
/// <param name="Cause">Immediate upstream occurrence verified by the host, if present.</param>
/// <param name="CauseScope">Verified provenance scope, required exactly when a cause exists.</param>
public sealed record IngressIdentity(ReleaseScope Scope, string Owner, string Actor, string Producer, long Revision,
    string? Tenant = null, string? SubjectNamespace = null, string? Cause = null, ReleaseScope? CauseScope = null);

/// <summary>Connects authenticated host state to one request. Reject missing, ambiguous, expired or revoked credentials.</summary>
public interface IIngressAuthority
{
    /// <summary>Evaluates the live authenticated binding and verifies any upstream cause independently of request fields.</summary>
    /// <returns>A single verified identity or a refusal.</returns>
    IngressIdentity Authenticate();

    /// <summary>Checks whether the source may propagate this specific correlation.</summary>
    /// <param name="identity">The current caller.</param>
    /// <param name="correlation">Bounded, syntactically valid value.</param>
    /// <returns>True only for a trusted mapping.</returns>
    bool AcceptCorrelation(IngressIdentity identity, string correlation);
}

/// <summary>Restricts callers to a detached set of host-approved isolation boundaries.</summary>
public sealed class IngressScopes
{
    private readonly Dictionary<ReleaseScope, string?> tenants = [];

    /// <summary>Rejects ambiguous allocations before accepting traffic.</summary>
    /// <param name="bindings">Complete set of allowed scope and tenant pairs. Isolated tenants require distinct scopes.</param>
    public IngressScopes(IEnumerable<(ReleaseScope Scope, string? Tenant)> bindings)
    {
        foreach (var (scope, tenant) in bindings)
        {
            if (tenant != null)
            {
                ReleaseScope.Coordinate(tenant);
            }
            if (scope is null || !tenants.TryAdd(scope, tenant))
            {
                throw new ArgumentException("Ambiguous isolation scope.");
            }
        }
        if (tenants.Count == 0)
        {
            throw new ArgumentException("Missing isolation scope.");
        }
    }

    /// <summary>Checks a live host binding against the allowed isolation map.</summary>
    /// <param name="identity">Authenticated caller to constrain.</param>
    internal void Verify(IngressIdentity identity)
    {
        if (identity?.Scope is null || identity.Revision <= 0 ||
            !tenants.TryGetValue(identity.Scope, out var tenant) || tenant != identity.Tenant ||
            (identity.Cause is null) != (identity.CauseScope is null) ||
            identity.Cause != null && (identity.CauseScope != identity.Scope || !IngressMetadata.ValidId(identity.Cause)))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        ReleaseScope.Coordinate(identity.Owner);
        ReleaseScope.Coordinate(identity.Actor);
        ReleaseScope.Coordinate(identity.Producer);
        if (identity.SubjectNamespace != null)
        {
            ReleaseScope.Coordinate(identity.SubjectNamespace);
        }
    }
}

/// <summary>Pins the caller through a single asynchronous interaction without ambient state.</summary>
internal sealed class IngressSession
{
    private readonly IIngressAuthority authority;

    /// <summary>Validates host provenance and diagnostic propagation before any directory operation.</summary>
    /// <param name="authority">Trusted per-call binding.</param>
    /// <param name="scopes">Allowed tenant allocations.</param>
    /// <param name="correlation">Optional incoming correlation.</param>
    internal IngressSession(IIngressAuthority authority, IngressScopes scopes, string? correlation)
    {
        this.authority = authority;
        Identity = authority.Authenticate();
        scopes.Verify(Identity);
        if (correlation != null && !authority.AcceptCorrelation(Identity, correlation))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        Correlation = correlation;
    }

    /// <summary>Gives the trusted snapshot for the current interaction.</summary>
    internal IngressIdentity Identity
    {
        get;
    }

    /// <summary>Gives the approved inbound correlation or null when absent.</summary>
    internal string? Correlation
    {
        get;
    }

    /// <summary>Rejects a changed identity or a grant from a different source.</summary>
    /// <param name="grant">Live action-specific grant.</param>
    internal void Check(AdmissionAccess grant)
    {
        if (authority.Authenticate() != Identity || grant.Scope != Identity.Scope || grant.Owner != Identity.Owner ||
            grant.Actor != Identity.Actor || grant.Producer != Identity.Producer || grant.Tenant != Identity.Tenant ||
            grant.PermissionRevision != Identity.Revision ||
            grant.SubjectNamespace != null && grant.SubjectNamespace != Identity.SubjectNamespace ||
            Correlation != null && !authority.AcceptCorrelation(Identity, Correlation))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
    }
}
