using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.HumanTasks;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Proposes a complete replacement of draft text under an expected edit revision.</summary>
/// <param name="Scope">Authorized environment and catalog.</param>
/// <param name="Key">Exact release family and version.</param>
/// <param name="ExpectedRevision">Current edit number, or zero to start a new draft.</param>
/// <param name="ChangeId">Stable identifier of the original command.</param>
/// <param name="Format">Declared json or yaml syntax.</param>
/// <param name="Source">Original text, including invalid or unfinished content.</param>
/// <param name="Actor">Authenticated principal provided by the trusted host.</param>
/// <param name="Reason">Reason supplied for this operation.</param>
public sealed record DraftEdit(
    ReleaseScope Scope,
    ReleaseKey Key,
    long ExpectedRevision,
    Guid ChangeId,
    string Format,
    string Source,
    string Actor,
    string Reason);

/// <summary>Preserves one accepted edit independently of publication and activation.</summary>
/// <param name="Edit">Original replacement command.</param>
/// <param name="Revision">Positive edit number assigned on save.</param>
/// <param name="SourceDigest">SHA-256 of the original UTF-8 source.</param>
/// <param name="AtUtc">UTC time of the original record.</param>
public sealed record DraftRecord(
    DraftEdit Edit,
    long Revision,
    string SourceDigest,
    DateTimeOffset AtUtc);

/// <summary>Identifies a specific approved draft and immutable publication request.</summary>
/// <param name="Scope">Authorized environment and catalog.</param>
/// <param name="Key">Exact release family and version.</param>
/// <param name="Revision">Exact reviewed edit.</param>
/// <param name="ChangeId">Stable identifier of the original command.</param>
/// <param name="SourceDigest">SHA-256 of the original UTF-8 source.</param>
/// <param name="ReviewDigest">Digest of the scoped edit and deployment reviewed before publication.</param>
/// <param name="Publisher">Authenticated actor requesting publication.</param>
/// <param name="Reason">Original publication justification.</param>
public sealed record DraftReview(
    ReleaseScope Scope,
    ReleaseKey Key,
    long Revision,
    Guid ChangeId,
    string SourceDigest,
    string ReviewDigest,
    string Publisher,
    string Reason);

/// <summary>Supplies independently registered task services and trusted policy for one release.</summary>
/// <param name="Bindings">Selected links and allowed services.</param>
/// <param name="Policy">Host authority, actions, calendars and timer rules.</param>
/// <param name="Registry">Exact installed service identities.</param>
/// <param name="Owner">Allowed case owner.</param>
/// <param name="Producer">Only allowed admission producer.</param>
public sealed record TimedDependencies(
    BindingPlan Bindings,
    TaskPolicy Policy,
    ServiceRegistry Registry,
    string Owner,
    string Producer);

/// <summary>Describes the trusted publication target independently of the proposed source.</summary>
/// <param name="Deployment">Exact approved executable and release dependencies.</param>
/// <param name="Timing">Installed task services, or null for a service-free release.</param>
public sealed record ReviewInstallation(
    DeploymentPin Deployment,
    TimedDependencies? Timing);

/// <summary>Names retained restoration evidence independently verified by the authorized host.</summary>
/// <param name="Digest">Digest of the immutable coverage report, including scope, release and recovery obligations.</param>
/// <param name="Generation">Positive version of the complete placement inventory.</param>
/// <param name="ValidUntilUtc">Exclusive UTC evidence expiry.</param>
/// <param name="Complete">True only when every shared and dedicated source responded.</param>
/// <param name="Drained">True when admissions, effects, waits and recoverable work have drained.</param>
/// <param name="RecoveryReady">True after verifying ingress fences, backup retention and restoration instructions.</param>
public sealed record ArchiveCoverage(
    string Digest,
    long Generation,
    DateTimeOffset ValidUntilUtc,
    bool Complete,
    bool Drained,
    bool RecoveryReady)
{
    /// <summary>Gets the identity of the complete proof submitted with a particular archive decision.</summary>
    public string ReceiptDigest => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        Version = 1,
        Digest,
        Generation,
        ValidUntilUtc.UtcTicks,
        Complete,
        Drained,
        RecoveryReady
    })));
}

/// <summary>Requests a one-way retirement or archive without altering published content.</summary>
/// <param name="Scope">Authorized environment and catalog.</param>
/// <param name="Key">Exact release family and version.</param>
/// <param name="ChangeId">Stable identifier of the original command.</param>
/// <param name="Stage">Retired or Archived.</param>
/// <param name="PlanDigest">Digest of the exact compiled release and its active dependencies.</param>
/// <param name="Actor">Authenticated principal provided by the trusted host.</param>
/// <param name="Reason">Reason supplied for this operation.</param>
/// <param name="Coverage">Required for an archive and absent for retirement.</param>
public sealed record LifecycleChange(
    ReleaseScope Scope,
    ReleaseKey Key,
    Guid ChangeId,
    string Stage,
    string PlanDigest,
    string Actor,
    string Reason,
    ArchiveCoverage? Coverage);

/// <summary>Reports one committed lifecycle receipt without reinterpreting prior runs.</summary>
/// <param name="Scope">Authorized environment and catalog.</param>
/// <param name="Key">Exact release family and version.</param>
/// <param name="Stage">One of Published, Retired or Archived.</param>
/// <param name="PlanDigest">Digest of the exact compiled release and its active dependencies.</param>
/// <param name="ChangeId">Stable identifier of the original command.</param>
/// <param name="Actor">Authenticated principal provided by the trusted host.</param>
/// <param name="Reason">Reason supplied for this operation.</param>
/// <param name="AtUtc">UTC time of the original record.</param>
/// <param name="CoverageDigest">Identity of the full archive proof, as returned by ArchiveCoverage.ReceiptDigest.</param>
public sealed record ReleaseDisposition(
    ReleaseScope Scope,
    ReleaseKey Key,
    string Stage,
    string PlanDigest,
    Guid ChangeId,
    string Actor,
    string Reason,
    DateTimeOffset AtUtc,
    string? CoverageDigest);

/// <summary>Provides independent authorization, deployment policy and retained evidence from trusted composition.</summary>
public interface IAuthoringAuthority
{
    /// <summary>Throws when the current principal lacks authority for this scoped action.</summary>
    /// <param name="scope">Host-selected catalog.</param>
    /// <param name="key">Exact release version.</param>
    /// <param name="action">Requested read, save, review, publish, retire or archive action.</param>
    /// <param name="actor">Authenticated principal, independent of the source document.</param>
    void Demand(ReleaseScope scope, ReleaseKey key, string action, string actor);

    /// <summary>Resolves the current trusted installation without running the authored workflow.</summary>
    /// <param name="scope">Authorized environment and catalog.</param>
    /// <param name="key">Exact release identity.</param>
    /// <returns>The deployment and dependencies, or null when no installation is ready.</returns>
    ReviewInstallation? Resolve(ReleaseScope scope, ReleaseKey key);

    /// <summary>Checks the exact stored attestation locally within the archive transaction. Must not perform external calls.</summary>
    /// <param name="scope">Trusted evidence partition.</param>
    /// <param name="key">Exact retired release.</param>
    /// <param name="digest">Expected release plan digest.</param>
    /// <param name="coverage">Report identity, completeness and restoration status to authenticate.</param>
    /// <param name="now">Trusted database time for freshness checks.</param>
    /// <returns>True only for the independently verified current inventory, complete drain, ingress fence and restoration proof.</returns>
    bool VerifyArchive(ReleaseScope scope, ReleaseKey key, string digest, ArchiveCoverage coverage, DateTimeOffset now);
}

/// <summary>Defines the atomic catalog operations required by a trusted authoring coordinator.</summary>
public interface IReleaseAuthoringStore
{
    /// <summary>Appends an edit if the expected revision is current and the release is unpublished.</summary>
    /// <param name="edit">Authorized replacement and replay identity.</param>
    /// <param name="cancellationToken">Cancels the save.</param>
    /// <returns>The accepted edit or its original receipt on identical replay.</returns>
    Task<DraftRecord> SaveAsync(DraftEdit edit, CancellationToken cancellationToken);

    /// <summary>Reads one exact revision or the latest draft under a scoped release key.</summary>
    /// <param name="scope">Authorized catalog.</param>
    /// <param name="key">Selected version.</param>
    /// <param name="revision">Positive edit number, or null for latest.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The stored record, or null if absent.</returns>
    Task<DraftRecord?> ReadAsync(ReleaseScope scope, ReleaseKey key, long? revision, CancellationToken cancellationToken);

    /// <summary>Returns an exact authorized replay or atomically verifies the latest edit and claims the release.</summary>
    /// <param name="review">Scoped publication command and expected review identity.</param>
    /// <param name="create">Trusted artifact factory for new claims only. Verify its output against the locked edit and current installation.</param>
    /// <param name="cancellationToken">Cancels publication before commit.</param>
    /// <returns>The first publication with original provenance, even when its installation is no longer available.</returns>
    Task<ReleaseArtifact> PublishAsync(DraftReview review, Func<ReleaseArtifact> create, CancellationToken cancellationToken);

    /// <summary>Commits one lifecycle step under route and outstanding-work guards.</summary>
    /// <param name="change">Authorized retirement or archive.</param>
    /// <param name="cancellationToken">Cancels the change before commit.</param>
    /// <returns>The durable receipt for this command.</returns>
    Task<ReleaseDisposition> ChangeAsync(LifecycleChange change, CancellationToken cancellationToken);

    /// <summary>Reads the current lifecycle of a published release.</summary>
    /// <param name="scope">Authorized catalog.</param>
    /// <param name="key">Exact release version.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>Latest disposition, or null before publication.</returns>
    Task<ReleaseDisposition?> StatusAsync(ReleaseScope scope, ReleaseKey key, CancellationToken cancellationToken);
}
