using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Telemetry;

namespace RequestProcessing.Core.Workflow.Inspection;

/// <summary>Gives a public refusal code without exposing source or credential details.</summary>
public sealed class InspectionFailure : Exception
{
    /// <summary>Identifies a safe client response.</summary>
    /// <param name="code">Fixed error code.</param>
    internal InspectionFailure(string code) : base(code)
    {
        Code = code;
    }

    /// <summary>Gets the safe response code.</summary>
    public string Code
    {
        get;
    }
}

/// <summary>Combines exact public values with strict lower age bounds.</summary>
/// <param name="Status">Intake or a verified execution status.</param>
/// <param name="Definition">Definition family.</param>
/// <param name="Release">Exact release and version.</param>
/// <param name="Node">Current visible node.</param>
/// <param name="WaitKind">Current required wait.</param>
/// <param name="StatusLongerThan">Age of the current status.</param>
/// <param name="WaitLongerThan">Age of the same selected wait.</param>
/// <param name="Code">Visible open issue code.</param>
/// <param name="HasOpenIssue">Filter by current incidents.</param>
/// <param name="RunId">Opaque run reference.</param>
/// <param name="CorrelationId">Restricted cross-service reference.</param>
public sealed record RunFilter(string? Status = null, string? Definition = null, string? Release = null,
    string? Node = null, string? WaitKind = null, TimeSpan? StatusLongerThan = null,
    TimeSpan? WaitLongerThan = null, string? Code = null, bool? HasOpenIssue = null, string? RunId = null,
    string? CorrelationId = null);

/// <summary>Returns a bounded page of the authorized result at one instant.</summary>
/// <param name="Items">Visible entries in stable order.</param>
/// <param name="Total">Total within the same filter and source coverage.</param>
/// <param name="Coverage">As-of and source health.</param>
/// <param name="Next">Opaque continuation token or null.</param>
public sealed record InspectionPage<T>(IReadOnlyList<T> Items, int Total, InspectionCoverage Coverage,
    string? Next);

/// <summary>Separates query time, coverage and source health from run progress.</summary>
/// <param name="AsOfUtc">Fixed instant for age filters across all pages.</param>
/// <param name="ObservedUtc">When this source snapshot was read.</param>
/// <param name="Partial">Some authorized history could be missing.</param>
/// <param name="Stale">The source or view could be behind.</param>
/// <param name="Available">The source responded.</param>
/// <param name="Health">Measurements within the granted scope.</param>
public sealed record InspectionCoverage(DateTimeOffset AsOfUtc, DateTimeOffset ObservedUtc, bool Partial,
    bool Stale, bool Available, WorkflowHealth Health);

/// <summary>Summarizes the last verified visit or intake without inferring a business outcome.</summary>
/// <param name="RunId">Stable public run reference.</param>
/// <param name="Definition">Pinned family.</param>
/// <param name="Release">Release identity.</param>
/// <param name="Machine">Machine identity.</param>
/// <param name="Purpose">Case purpose.</param>
/// <param name="AcceptedUtc">Original admission.</param>
/// <param name="StartedUtc">First observed visit.</param>
/// <param name="Revision">Last verified run revision.</param>
/// <param name="Sequence">Last contiguous observation.</param>
/// <param name="Status">Intake or current execution state.</param>
/// <param name="StatusSinceUtc">Entry or last change to the current status.</param>
/// <param name="LastProgressUtc">Last substantive change.</param>
/// <param name="CompletedUtc">Verified completion.</param>
/// <param name="Visit">Visit ordinal or zero during intake.</param>
/// <param name="CompletedVisits">Number of closed visits including a terminal one.</param>
/// <param name="Node">Visible current node.</param>
/// <param name="WaitKind">Primary wait.</param>
/// <param name="WaitSinceUtc">Start of the primary wait.</param>
/// <param name="DueUtc">Recorded deadline or retry.</param>
/// <param name="Overdue">At least one outstanding deadline passed.</param>
/// <param name="OpenIssues">Number of unresolved incidents.</param>
/// <param name="LatestCode">Permitted current code.</param>
/// <param name="CorrelationId">Permitted correlation.</param>
/// <param name="Placement">Permitted logical placement.</param>
/// <param name="Stale">Run or source may lag.</param>
/// <param name="Partial">Run or source is incomplete.</param>
public sealed record RunSummary(string RunId, string Definition, string Release, string Machine, string Purpose,
    DateTimeOffset AcceptedUtc, DateTimeOffset? StartedUtc, long Revision, long Sequence, string Status,
    DateTimeOffset StatusSinceUtc, DateTimeOffset LastProgressUtc, DateTimeOffset? CompletedUtc, int Visit,
    int CompletedVisits, string? Node, string? WaitKind, DateTimeOffset? WaitSinceUtc, DateTimeOffset? DueUtc,
    bool Overdue, int OpenIssues, string? LatestCode, string? CorrelationId, PlacementRef? Placement,
    bool Stale, bool Partial);

/// <summary>Contains a scoped timeline and the current prerequisites.</summary>
/// <param name="Summary">Last verified state.</param>
/// <param name="Visits">Occurrences in entry order.</param>
/// <param name="Obligations">Current obligations including optional work.</param>
/// <param name="Coverage">Coverage for this read.</param>
public sealed record RunDetail(RunSummary Summary, IReadOnlyList<VisitView> Visits,
    IReadOnlyList<ObligationView> Obligations, InspectionCoverage Coverage);

/// <summary>Describes one historical occurrence independently of its node label.</summary>
/// <param name="VisitId">Stable occurrence.</param>
/// <param name="Visit">Ordinal.</param>
/// <param name="Node">Approved label.</param>
/// <param name="Status">Last status in this occurrence.</param>
/// <param name="EnteredUtc">Entry time.</param>
/// <param name="StatusSinceUtc">First time of the final status.</param>
/// <param name="ExitedUtc">Transition time or null.</param>
/// <param name="ExitReason">Permitted exit classification.</param>
/// <param name="TaskId">Authorized activation.</param>
/// <param name="Obligations">Last obligations before exit or at the current visit.</param>
/// <param name="Operations">Originating operations.</param>
/// <param name="Issues">Linked incident references.</param>
/// <param name="Progress">Most recent absolute measurements.</param>
public sealed record VisitView(string VisitId, int Visit, string? Node, string Status,
    DateTimeOffset EnteredUtc, DateTimeOffset StatusSinceUtc, DateTimeOffset? ExitedUtc, string? ExitReason,
    string? TaskId, IReadOnlyList<ObligationView> Obligations, IReadOnlyList<string> Operations,
    IReadOnlyList<string> Issues, IReadOnlyList<MeasuredWork> Progress);

/// <summary>Joins one occurrence to its permitted evidence.</summary>
/// <param name="Visit">Requested occurrence.</param>
/// <param name="Attempts">Attempt facts for that occurrence.</param>
/// <param name="Issues">Related incidents including subsequent resolutions.</param>
/// <param name="Coverage">Coverage for this read.</param>
public sealed record VisitDetail(VisitView Visit, IReadOnlyList<AttemptView> Attempts,
    IReadOnlyList<IssueView> Issues, InspectionCoverage Coverage);

/// <summary>Describes an outstanding requirement without exposing the provider queue.</summary>
/// <param name="Status">Execution status of this obligation.</param>
/// <param name="WaitKind">Kind of wait.</param>
/// <param name="SinceUtc">Start of this obligation.</param>
/// <param name="DueUtc">Original deadline or retry instant.</param>
/// <param name="OperationId">Permitted operation reference.</param>
/// <param name="Required">Whether the obligation prevents advancement.</param>
public sealed record ObligationView(string Status, string? WaitKind, DateTimeOffset SinceUtc,
    DateTimeOffset? DueUtc, string? OperationId, bool Required);

/// <summary>Reports one observation of an invocation, receipt lookup or disposition.</summary>
/// <param name="Sequence">Observation number.</param>
/// <param name="VisitId">Originating occurrence.</param>
/// <param name="OperationId">Stable logical operation.</param>
/// <param name="AttemptId">Invocation authorization.</param>
/// <param name="Number">Invocation ordinal.</param>
/// <param name="Limit">Policy budget.</param>
/// <param name="Policy">Policy revision.</param>
/// <param name="Stage">Class of evidence.</param>
/// <param name="Code">Permitted fixed disposition.</param>
/// <param name="Probe">Receipt check ordinal or zero.</param>
/// <param name="AtUtc">Source time.</param>
/// <param name="DueUtc">Next safe invocation.</param>
/// <param name="Receipt">Authorized receipt reference.</param>
public sealed record AttemptView(long Sequence, string VisitId, string OperationId, string AttemptId,
    int Number, int Limit, string Policy, string Stage, string? Code, int Probe, DateTimeOffset AtUtc,
    DateTimeOffset? DueUtc, string? Receipt);

/// <summary>Groups occurrences for one incident and preserves its resolution.</summary>
/// <param name="Id">Incident identity.</param>
/// <param name="VisitId">Affected occurrence.</param>
/// <param name="OperationId">Affected operation when permitted.</param>
/// <param name="Code">Latest allowed code.</param>
/// <param name="Severity">Fixed severity.</param>
/// <param name="SafeMessage">Public description.</param>
/// <param name="FirstUtc">First report.</param>
/// <param name="LastUtc">Latest occurrence excluding resolution.</param>
/// <param name="Count">Distinct occurrences.</param>
/// <param name="ResolvedUtc">Closure evidence time.</param>
/// <param name="History">Ordered reports and closure.</param>
public sealed record IssueView(string Id, string VisitId, string? OperationId, string Code, string Severity,
    string SafeMessage, DateTimeOffset FirstUtc, DateTimeOffset LastUtc, int Count, DateTimeOffset? ResolvedUtc,
    IReadOnlyList<IssueChange> History);

/// <summary>Retains a distinct incident event.</summary>
/// <param name="Sequence">Observation number.</param>
/// <param name="AtUtc">Source time.</param>
/// <param name="Event">Opened, updated or resolved.</param>
/// <param name="Code">Permitted classification.</param>
/// <param name="Resolution">Permitted evidence class.</param>
public sealed record IssueChange(long Sequence, DateTimeOffset AtUtc, string Event, string Code,
    string? Resolution);
