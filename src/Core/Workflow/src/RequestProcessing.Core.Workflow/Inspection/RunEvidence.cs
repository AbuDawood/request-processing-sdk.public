using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Inspection;

/// <summary>Reads a repeatable, bounded slice of verified facts with no authority to execute work.</summary>
public interface IInspectionSource
{
    /// <summary>Loads only authorized evidence and scoped health measurements from the installed source.</summary>
    /// <param name="grant">Current grant from the trusted host.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Source coverage and the original observations, independent of delivery order.</returns>
    Task<InspectionSlice> ReadAsync(InspectionGrant grant, CancellationToken cancellationToken);
}

/// <summary>Restricts inspection to a current authority, independently of submission and recovery rights.</summary>
/// <param name="Scope">Host environment and catalog.</param>
/// <param name="Tenant">Exact tenant or the unqualified partition.</param>
/// <param name="Placement">Logical group and generation.</param>
/// <param name="Owner">Business authority permitted for this read.</param>
/// <param name="Actor">Authenticated reader.</param>
/// <param name="PermissionRevision">Positive version changed on revocation or reassignment.</param>
/// <param name="SubjectNamespace">Restrict to one subject namespace when set.</param>
/// <param name="Purpose">Restrict to one case purpose when set.</param>
/// <param name="Release">Restrict to a pinned release when set.</param>
/// <param name="Diagnostics">Allow issue codes, error history and technical measurements.</param>
/// <param name="Correlation">Permit correlation references in diagnostics.</param>
/// <param name="TerminalLabels">Allow terminal node names which could reveal a decision.</param>
/// <param name="ShowPlacement">Permit the logical group label and generation.</param>
/// <param name="ShowOperations">Allow task, operation, receipt and attempt references.</param>
public sealed record InspectionGrant(ReleaseScope Scope, string? Tenant, PlacementRef Placement, string Owner,
    string Actor, long PermissionRevision, string? SubjectNamespace = null, string? Purpose = null,
    string? Release = null, bool Diagnostics = false, bool Correlation = false, bool TerminalLabels = false,
    bool ShowPlacement = false, bool ShowOperations = false);

/// <summary>Reports a consistent read and its independent source coverage.</summary>
/// <param name="Runs">At most 500 authorized runs including intake.</param>
/// <param name="ObservedUtc">Original observation instant.</param>
/// <param name="Partial">Some authorized evidence or installations are missing.</param>
/// <param name="Stale">The slice may lag committed evidence.</param>
/// <param name="Available">The installed source could be read.</param>
/// <param name="Backlog">Outstanding work within this permission boundary.</param>
/// <param name="OldestReadyUtc">Original time of oldest ready work.</param>
/// <param name="LatestSourceUtc">High-water time at source.</param>
/// <param name="ProjectedThroughUtc">High-water time incorporated into the read.</param>
public sealed record InspectionSlice(IReadOnlyList<RunEvidence> Runs, DateTimeOffset ObservedUtc,
    bool Partial = false, bool Stale = false, bool Available = true, long Backlog = 0,
    DateTimeOffset? OldestReadyUtc = null, DateTimeOffset? LatestSourceUtc = null,
    DateTimeOffset? ProjectedThroughUtc = null);

/// <summary>Pins the original authorized intake, immutable references and the expected extent of its history.</summary>
/// <param name="Scope">Trusted original catalog.</param>
/// <param name="Tenant">Original tenant.</param>
/// <param name="Placement">Original placement.</param>
/// <param name="Owner">Authorized authority.</param>
/// <param name="SubjectNamespace">Public subject partition without a subject identifier.</param>
/// <param name="Purpose">Purpose authorized at intake.</param>
/// <param name="RunId">Opaque stable run reference.</param>
/// <param name="Definition">Pinned definition family.</param>
/// <param name="Release">Release name and version.</param>
/// <param name="Machine">Machine name and revision.</param>
/// <param name="AcceptedUtc">Committed admission time.</param>
/// <param name="HighWater">Expected last public observation number, zero before a committed visit.</param>
/// <param name="Observations">Verified facts including possible duplicates or holes.</param>
/// <param name="CorrelationId">Optional approved opaque reference.</param>
public sealed record RunEvidence(ReleaseScope Scope, string? Tenant, PlacementRef Placement, string Owner,
    string SubjectNamespace, string Purpose, string RunId, string Definition, string Release, string Machine,
    DateTimeOffset AcceptedUtc, long HighWater, IReadOnlyList<RunObservation> Observations,
    string? CorrelationId = null);

/// <summary>Records a verified visit snapshot and its optional changes.</summary>
/// <param name="EventId">Immutable identity within the run.</param>
/// <param name="Sequence">Contiguous observation number from one.</param>
/// <param name="Revision">Positive committed run revision.</param>
/// <param name="AtUtc">Authoritative source time.</param>
/// <param name="VisitId">Unique occurrence, stable through a retry.</param>
/// <param name="Visit">One-based occurrence ordinal.</param>
/// <param name="Node">Approved graph label.</param>
/// <param name="Obligations">All current obligations with stable identities.</param>
/// <param name="Terminal">Verified entry and exit of a terminal visit.</param>
/// <param name="TaskId">Associated task activation.</param>
/// <param name="Attempt">One fact about an invocation or lookup.</param>
/// <param name="Issue">One distinct occurrence or resolution.</param>
/// <param name="ExitReason">Safe cause of exit from the prior visit.</param>
/// <param name="Progress">Optional versioned measurement.</param>
public sealed record RunObservation(string EventId, long Sequence, long Revision, DateTimeOffset AtUtc,
    string VisitId, int Visit, string Node, IReadOnlyList<RunObligation> Obligations, bool Terminal = false,
    string? TaskId = null, AttemptEvidence? Attempt = null, IssueEvidence? Issue = null,
    string? ExitReason = null, MeasuredWork? Progress = null);

/// <summary>Represents a single recorded prerequisite of the current visit.</summary>
/// <param name="Id">Stable across deliveries of the same wait.</param>
/// <param name="Status">Verified obligation status.</param>
/// <param name="WaitKind">Human, operation, signal or timer in lower case.</param>
/// <param name="DueUtc">Original deadline or earliest safe retry.</param>
/// <param name="OperationId">Originating logical operation.</param>
/// <param name="Required">Whether this work gates progression.</param>
public sealed record RunObligation(string Id, string Status, string? WaitKind = null,
    DateTimeOffset? DueUtc = null, string? OperationId = null, bool Required = true);

/// <summary>Describes one invocation event with independently numbered receipt probes.</summary>
/// <param name="OperationId">Stable logical operation.</param>
/// <param name="AttemptId">Original invocation authorization.</param>
/// <param name="Number">One-based invocation number.</param>
/// <param name="Limit">Authorized send budget.</param>
/// <param name="Policy">Immutable policy revision.</param>
/// <param name="Stage">Class of evidence.</param>
/// <param name="Code">Fixed disposition.</param>
/// <param name="Probe">Independent lookup ordinal or zero.</param>
/// <param name="DueUtc">Scheduled retry.</param>
/// <param name="Receipt">Authorized opaque receipt reference.</param>
/// <param name="OriginVisitId">Originating occurrence when different from the current visit.</param>
public sealed record AttemptEvidence(string OperationId, string AttemptId, int Number, int Limit, string Policy,
    string Stage, string Code, int Probe = 0, DateTimeOffset? DueUtc = null, string? Receipt = null,
    string? OriginVisitId = null);

/// <summary>Records one occurrence or a verified resolution of an incident.</summary>
/// <param name="Id">Stable for this incident only.</param>
/// <param name="Code">Fixed diagnostic code.</param>
/// <param name="OperationId">Affected work.</param>
/// <param name="Resolution">Allow-listed confirming evidence when closing.</param>
/// <param name="OriginVisitId">Affected occurrence when different from the current visit.</param>
public sealed record IssueEvidence(string Id, string Code, string? OperationId = null,
    string? Resolution = null, string? OriginVisitId = null);

/// <summary>Provides absolute progress for one registered operation contract.</summary>
/// <param name="OperationId">Logical invocation.</param>
/// <param name="Contract">Trusted versioned measurement contract.</param>
/// <param name="Unit">Public unit code.</param>
/// <param name="Sequence">Increasing result sequence.</param>
/// <param name="Value">Absolute completed amount.</param>
/// <param name="Total">Fixed positive amount.</param>
public sealed record MeasuredWork(string OperationId, string Contract, string Unit, long Sequence, long Value,
    long Total);
