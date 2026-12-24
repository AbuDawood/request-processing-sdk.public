using RequestProcessing.Core.Workflow.Capabilities;

namespace RequestProcessing.Core.Workflow.HumanTasks;

/// <summary>Records an authority's versioned responsibility target.</summary>
/// <param name="Reference">Opaque assignment key.</param>
/// <param name="Revision">Positive responsibility revision.</param>
/// <param name="Kind">User or CandidatePool.</param>
/// <param name="Target">Individual or pool handle.</param>
/// <param name="Effective">Recorded fixture instant.</param>
/// <param name="Reason">Synthetic reason code.</param>
public sealed record AssignmentEvidence(string Reference, long Revision, string Kind, string Target, DateTimeOffset Effective, string Reason);

/// <summary>Correlates exactly one resolution with its originating wait.</summary>
/// <param name="Run">Private simulation run.</param>
/// <param name="Activation">Task ordinal.</param>
/// <param name="Visit">Public visit ordinal.</param>
/// <param name="MinimumRevision">Lowest acceptable revision.</param>
/// <param name="Producer">Pinned resolver.</param>
/// <param name="InputDigest">Canonical typed input digest.</param>
/// <param name="Operation">Stable scoped occurrence key.</param>
public sealed record ResolutionIntent(Guid Run, int Activation, int Visit, long MinimumRevision, CapabilityRef Producer, string InputDigest, string Operation);

/// <summary>Captures an immutable response to an explicit routing query.</summary>
/// <param name="Intent">Exact originating request.</param>
/// <param name="Outcome">Declared resolver result.</param>
/// <param name="Assignment">Authoritative target.</param>
public sealed record AssignmentReply(ResolutionIntent Intent, string Outcome, AssignmentEvidence Assignment);
