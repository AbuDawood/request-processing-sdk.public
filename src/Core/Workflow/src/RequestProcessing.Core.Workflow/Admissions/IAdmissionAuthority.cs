using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Admissions;

/// <summary>Identifies exactly one permission granted by the host.</summary>
public enum AdmissionAction
{
    /// <summary>Submit a command and recover only its receipt.</summary>
    Submit = 1,
    /// <summary>Read original evidence by case and purpose.</summary>
    ReadCase,
    /// <summary>Read original evidence by public run.</summary>
    ReadRun,
    /// <summary>Present a result for a protected reply reference.</summary>
    Reply
}

/// <summary>Describes a host-authenticated caller with a locally guarded permission revision.</summary>
/// <param name="Scope">Authorized environment and isolation scope, including any tenant boundary.</param>
/// <param name="Owner">Business authority whose case was authorized.</param>
/// <param name="Actor">Authenticated principal for audit.</param>
/// <param name="Producer">Stable authenticated command source.</param>
/// <param name="PermissionRevision">Positive revision invalidated on permission change.</param>
/// <param name="Action">The sole authorized interaction.</param>
/// <param name="Tenant">Trusted qualifier within scope or absent.</param>
/// <param name="SubjectNamespace">Optional host restriction on subjects visible to this grant.</param>
public sealed record AdmissionAccess(ReleaseScope Scope, string Owner, string Actor, string Producer,
    long PermissionRevision, AdmissionAction Action, string? Tenant = null, string? SubjectNamespace = null)
{
    /// <summary>Refuses an invalid or mismatched host grant before contacting a store.</summary>
    /// <param name="identity">Known subject or null when locating by run.</param>
    /// <param name="action">Permission demanded by the coordinator.</param>
    internal void Verify(CaseIdentity? identity, AdmissionAction action)
    {
        if (Action != action || Scope is null || PermissionRevision <= 0 ||
            identity != null && (Scope != identity.Scope || Owner != identity.Owner ||
                SubjectNamespace != null && SubjectNamespace != identity.SubjectNamespace))
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        ReleaseScope.Coordinate(Owner);
        ReleaseScope.Coordinate(Actor);
        ReleaseScope.Coordinate(Producer);
        if (SubjectNamespace != null)
        {
            ReleaseScope.Coordinate(SubjectNamespace);
        }
        if (Tenant != null)
        {
            ReleaseScope.Coordinate(Tenant);
        }
    }
}

/// <summary>Describes the trusted business selection independently of the chosen release.</summary>
/// <param name="Coordinate">Catalog route coordinate understood by the host.</param>
/// <param name="Variant">Explicit authorized selection variant.</param>
/// <param name="Revision">Host rule revision guarded separately from activation.</param>
/// <param name="Workload">Optional trusted placement qualifier.</param>
public sealed record AdmissionRoute(string Coordinate, string Variant, long Revision, string? Workload = null);

/// <summary>Supplies live authorization and selection from a trusted host. Refuse unauthorized requests with ReleaseFailure.</summary>
public interface IAdmissionAuthority
{
    /// <summary>Authorizes the subject and purpose independently of current route availability.</summary>
    /// <param name="identity">Requested stable host subject.</param>
    /// <param name="purpose">Purpose being submitted, including for a retry.</param>
    /// <returns>The verified grant or a refusal without disclosing existence.</returns>
    AdmissionAccess AuthorizeSubmit(CaseIdentity identity, string purpose);

    /// <summary>Authorizes inspection of the original input independently of submission.</summary>
    /// <param name="identity">Exact scoped subject.</param>
    /// <param name="purpose">The specific purpose to inspect.</param>
    /// <returns>A live case evidence grant or a refusal without disclosing existence.</returns>
    AdmissionAccess AuthorizeCaseRead(CaseIdentity identity, string purpose);

    /// <summary>Checks operational access before any run lookup.</summary>
    /// <param name="runId">Public run requested under the authenticated host scope.</param>
    /// <returns>The grant for this run or a refusal.</returns>
    AdmissionAccess AuthorizeRun(Guid runId);

    /// <summary>Chooses a route only for an absent purpose.</summary>
    /// <param name="command">Authorized immutable request.</param>
    /// <returns>The independently versioned business decision.</returns>
    AdmissionRoute Select(AdmissionCommand command);
}
