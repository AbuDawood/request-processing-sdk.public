using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Dispatch;

/// <summary>Binds a trusted worker to one installed deployment and placement generation.</summary>
/// <param name="Scope">Authorized catalog and environment.</param>
/// <param name="Placement">Registered group and generation served by this worker.</param>
/// <param name="Deployment">Exact installed release, manifest, provider and executable.</param>
/// <param name="ConfigurationDigest">Digest of the admitted activation including its generation.</param>
/// <param name="Lease">Lifetime measured against the catalog clock on each acquisition and renewal.</param>
public sealed record StartWorker(ReleaseScope Scope, PlacementRef Placement, DeploymentPin Deployment,
    string ConfigurationDigest, TimeSpan Lease);

/// <summary>Preserves the winning start's provenance independently of live worker permission.</summary>
/// <param name="Correlation">Stable correlation accepted at original intake.</param>
/// <param name="Occurrence">Original start occurrence and immediate cause of each dispatch.</param>
/// <param name="Cause">Verified upstream parent of the original start, if any.</param>
/// <param name="Tenant">Original trusted tenant qualifier.</param>
/// <param name="Workload">Original trusted workload qualifier.</param>
public sealed record StartContext(string Correlation, Guid Occurrence, string? Cause, string? Tenant, string? Workload);

/// <summary>Carries one checked historical admission with either a live lease or its confirmed result.</summary>
/// <param name="Admission">Original run, group, selection and retrievable input.</param>
/// <param name="Context">Original provenance retained at admission.</param>
/// <param name="ClaimId">Unique execution token, empty for a confirmed read.</param>
/// <param name="Generation">Increasing ownership generation independent of placement.</param>
/// <param name="ExpiresUtc">Database-clock expiry of a live lease.</param>
/// <param name="Reference">Stable reference if a send has already been authorized.</param>
/// <param name="Confirmation">Original committed evidence, if already confirmed.</param>
public sealed record StartClaim(AdmissionRecord Admission, StartContext Context, Guid ClaimId, long Generation,
    DateTimeOffset ExpiresUtc, string? Reference = null, StartConfirmation? Confirmation = null)
{
    /// <summary>Checks a detached claim against the canonical input retained by the admission store.</summary>
    /// <param name="canonical">Exact original Start envelope.</param>
    /// <returns>True when every byte matches the admitted input.</returns>
    public bool MatchesInput(byte[] canonical) => Admission.Matches(canonical);

    /// <summary>Derives a stable opaque reference from the admitted occurrence independently of lease ownership.</summary>
    /// <returns>The first 128 bits of the scoped start digest in lowercase hexadecimal.</returns>
    public string ProviderReference() =>
        PlacementOrigin.From(this).ProviderReference(Admission.Receipt.RunId, Context.Occurrence);
}
