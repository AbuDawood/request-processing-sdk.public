using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Ingress;

/// <summary>Names the exact protected operation a result claims to answer. Claims never grant permission.</summary>
/// <param name="Run">Original public run.</param>
/// <param name="Visit">Opaque public visit for this occurrence.</param>
/// <param name="Operation">Stable operation identity.</param>
/// <param name="Key">Effective idempotency key.</param>
/// <param name="InputDigest">Lowercase SHA-256 of the original input.</param>
/// <param name="Placement">Exact group and generation.</param>
/// <param name="Contract">Pinned service contract with version and digest.</param>
/// <param name="OwnerRevision">Required owner decision revision.</param>
public sealed record ReplyTarget(Guid Run, string Visit, string Operation, string Key, string InputDigest,
    PlacementRef Placement, CapabilityRef Contract, long OwnerRevision);

/// <summary>Describes one immutable historical callback association from the trusted reader.</summary>
/// <typeparam name="T">Result type bound by the original operation.</typeparam>
/// <param name="Reference">Opaque protected lookup reference.</param>
/// <param name="Scope">Owning isolation boundary.</param>
/// <param name="Tenant">Trusted optional qualifier.</param>
/// <param name="Owner">Original authority.</param>
/// <param name="Producer">Authenticated source expected to answer.</param>
/// <param name="Target">Exact operation and public visit.</param>
/// <param name="Correlation">Historical correlation to preserve.</param>
/// <param name="Cause">Expected immediate upstream occurrence, when required.</param>
/// <param name="Outcome">Permitted result name.</param>
/// <param name="ResultSchema">Historical schema pin independent of the local reader.</param>
/// <param name="Reader">Pinned result schema and typed reader.</param>
public sealed record ReplyAssociation<T>(string Reference, ReleaseScope Scope, string? Tenant, string Owner,
    string Producer, ReplyTarget Target, string Correlation, string? Cause, string Outcome, CapabilityRef ResultSchema,
    WorkflowDataContract<T> Reader);

/// <summary>Supplies current callback authority separately from a scoped historical lookup.</summary>
/// <typeparam name="T">Pinned result type.</typeparam>
public interface IReplyAuthority<T>
{
    /// <summary>Grants only the right to present a reply for this reference.</summary>
    /// <param name="reference">Claimed opaque reference.</param>
    /// <returns>A live reply grant or a refusal.</returns>
    AdmissionAccess AuthorizeReply(string reference);

    /// <summary>Reads immutable associations without waking or changing a workflow.</summary>
    /// <param name="grant">Verified caller and scope.</param>
    /// <param name="reference">Protected key within that scope.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Matching candidates, of which exactly one must exist.</returns>
    Task<IReadOnlyList<ReplyAssociation<T>>> FindAsync(AdmissionAccess grant, string reference,
        CancellationToken cancellationToken);
}

/// <summary>Confirms only a historical match, without authorizing a subsequent transition.</summary>
/// <param name="Run">Public run from history.</param>
/// <param name="Visit">Original public visit.</param>
/// <param name="Operation">Exact historical operation.</param>
/// <param name="Correlation">Recovered correlation.</param>
public sealed record ReplyMatch(Guid Run, string Visit, string Operation, string Correlation);
