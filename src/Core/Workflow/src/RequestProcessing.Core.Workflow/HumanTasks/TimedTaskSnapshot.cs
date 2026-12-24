using System.Collections.Immutable;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Simulation;

namespace RequestProcessing.Core.Workflow.HumanTasks;

/// <summary>Captures an independently authenticated task input for deterministic evaluation and recovery.</summary>
/// <param name="Id">Stable input identity assigned by its producer.</param>
/// <param name="Name">Declared fact, timer, or decision reservation disposition.</param>
/// <param name="VisitId">Public source occurrence, retained for delayed replies.</param>
/// <param name="Activation">Exact round ordinal, or zero outside the task.</param>
public sealed record TimedTaskInput(string Id, string Name, string VisitId, int Activation)
{
    /// <summary>Identifies the producer verified by the host, absent for scheduler wakes.</summary>
    public CapabilityRef? Producer
    {
        get; init;
    }

    /// <summary>Correlates a resolver, transfer or reserved decision outcome.</summary>
    public string? Operation
    {
        get; init;
    }

    /// <summary>Orders progress and final responses for the same conditional transfer.</summary>
    public long Sequence
    {
        get; init;
    }

    /// <summary>Provides the verified replacement assignment or business owner revision.</summary>
    public long Revision
    {
        get; init;
    }

    /// <summary>Identifies the authoritative responsibility target when one is supplied.</summary>
    public AssignmentEvidence? Assignment
    {
        get; init;
    }

    /// <summary>Contains the exact human request to reserve once.</summary>
    public DecisionAttempt? Attempt
    {
        get; init;
    }

    /// <summary>Gives the independently checked actor grant at reservation time.</summary>
    public TaskGrant? Grant
    {
        get; init;
    }

    /// <summary>Sets the authoritative new round anchor only on resubmission.</summary>
    public DateTimeOffset? RoundStartedAt
    {
        get; init;
    }
}

/// <summary>Retains the original source and authorization of one outstanding operation.</summary>
/// <param name="Operation">Stable operation identity.</param>
/// <param name="Slot">Enabled request slot.</param>
/// <param name="VisitId">Visit which authorized the request.</param>
/// <param name="Activation">Task ordinal.</param>
/// <param name="Revision">Minimum assignment for a query or expected assignment for a transfer.</param>
/// <param name="Producer">Pinned authority for the response.</param>
public sealed record TimedTaskRequest(string Operation, string Slot, string VisitId, int Activation, long Revision, CapabilityRef Producer);

/// <summary>Preserves one occurrence's absolute timer evidence.</summary>
/// <param name="Name">Enabled timer name.</param>
/// <param name="AnchorUtc">Verified effective time used to compute this deadline.</param>
/// <param name="DueUtc">Immutable UTC expiry computed by the installed calendar or elapsed rule.</param>
public sealed record TimedTaskClock(string Name, DateTimeOffset AnchorUtc, DateTimeOffset DueUtc);

/// <summary>Identifies one assignment in its original round.</summary>
/// <param name="Activation">Task ordinal protected by this target.</param>
/// <param name="Assignment">Verified assignment evidence.</param>
public sealed record TimedAssignment(int Activation, AssignmentEvidence Assignment);

/// <summary>Retains the accepted sequence even after a transfer completes.</summary>
/// <param name="Operation">Original transfer identity.</param>
/// <param name="Sequence">Response ordinal from the transfer authority.</param>
/// <param name="Name">Accepted progress or final outcome.</param>
/// <param name="Digest">Semantic digest excluding the transport message identifier.</param>
public sealed record TransferReceipt(string Operation, long Sequence, string Name, string Digest);

/// <summary>Identifies one accepted business owner outcome independently of transport retries.</summary>
/// <param name="Revision">Monotone owner revision.</param>
/// <param name="Producer">Authenticated sender.</param>
/// <param name="Name">Outcome applied at this revision.</param>
/// <param name="Operation">Original attempt when applicable.</param>
/// <param name="RoundStartedAt">Business anchor on verified resubmission.</param>
public sealed record TimedOwnerReceipt(long Revision, CapabilityRef Producer, string Name, string? Operation, DateTimeOffset? RoundStartedAt);

/// <summary>Captures confirmed native and task evidence for one run without any callable services or grants.</summary>
/// <param name="RunId">Original admission identity.</param>
/// <param name="Reference">Start authorization reference shared by all native observations.</param>
/// <param name="PlanDigest">Exact release, policy and dependency identity.</param>
/// <param name="Subject">Protected subject excluded from decision authority.</param>
/// <param name="Requester">Original requester excluded from decision authority.</param>
/// <param name="State">Most recently confirmed native state.</param>
/// <param name="VisitId">Public occurrence of the confirmed state.</param>
/// <param name="OwnerRevision">Last confirmed business revision.</param>
/// <param name="RoundStartedAt">Authoritative anchor preserved through rerouting.</param>
public sealed record TimedTaskSnapshot(Guid RunId, string Reference, string PlanDigest, string Subject, string Requester,
    string State, string VisitId, long OwnerRevision, DateTimeOffset RoundStartedAt)
{
    /// <summary>Counts committed native visits including the start.</summary>
    public int Visit
    {
        get; init;
    } = 1;

    /// <summary>Identifies the current task activation, or zero outside the task.</summary>
    public int Activation
    {
        get; init;
    } = 1;

    /// <summary>Retains the last allocated activation during correction or after completion.</summary>
    public int Round
    {
        get; init;
    } = 1;

    /// <summary>Tracks the minimum revision for an outstanding assignment query.</summary>
    public long AssignmentFloor
    {
        get; init;
    }

    /// <summary>Retains a reported target until the resolver confirms it.</summary>
    public AssignmentEvidence? Reported
    {
        get; init;
    }

    /// <summary>Names the currently actionable assignment, absent while authority is suspended.</summary>
    public AssignmentEvidence? Assignment
    {
        get; init;
    }

    /// <summary>Lists assignments in confirmation order across all rounds.</summary>
    public ImmutableArray<TimedAssignment> History
    {
        get; init;
    } = [];

    /// <summary>Preserves the one outstanding resolver or conditional transfer.</summary>
    public TimedTaskRequest? Pending
    {
        get; init;
    }

    /// <summary>Lists still armed timers of this exact occurrence.</summary>
    public ImmutableArray<TimedTaskClock> Timers
    {
        get; init;
    } = [];

    /// <summary>Retains the live human attempt through expiry and loss of acknowledgement.</summary>
    public DecisionReceipt? Reservation
    {
        get; init;
    }

    /// <summary>Identifies the original visit of a decision even while a transfer is deferred.</summary>
    public string? ReservationVisitId
    {
        get; init;
    }

    /// <summary>Lists previously settled human attempts without exposing them as callable work.</summary>
    public ImmutableArray<DecisionReceipt> Decisions
    {
        get; init;
    } = [];

    /// <summary>Preserves superseded transfer identities for comparing delayed results with the reported assignment.</summary>
    public ImmutableArray<TimedTaskRequest> Superseded
    {
        get; init;
    } = [];

    /// <summary>Retains the sequence and disposition of each observed transfer result.</summary>
    public ImmutableArray<TransferReceipt> Transfers
    {
        get; init;
    } = [];

    /// <summary>Lists accepted owner outcomes for deduplication across transports.</summary>
    public ImmutableArray<TimedOwnerReceipt> Outcomes
    {
        get; init;
    } = [];

    /// <summary>Indicates a committed terminal state which cannot reopen.</summary>
    public bool Closed
    {
        get; init;
    }

    /// <summary>Indicates conflicting evidence requiring reconciliation before further work.</summary>
    public bool Blocked
    {
        get; init;
    }
}

/// <summary>Describes the result of evaluation before any requested native transition commits.</summary>
public sealed class TimedTaskDecision
{
    /// <summary>Captures the checked input for later confirmation against its original source.</summary>
    /// <param name="status">Safe receipt disposition.</param>
    /// <param name="signal">Required native edge, absent for a local-only update.</param>
    /// <param name="digest">Evidence correlated to the native request.</param>
    /// <param name="snapshot">Local result or unchanged authoritative source while awaiting confirmation.</param>
    /// <param name="input">Authenticated input selected by the evaluator.</param>
    internal TimedTaskDecision(string status, string? signal, string digest, TimedTaskSnapshot snapshot, TimedTaskInput input)
    {
        Status = status;
        Signal = signal;
        Digest = digest;
        Snapshot = snapshot;
        Input = input;
    }

    /// <summary>Reports the disposition without disclosing business data.</summary>
    public string Status
    {
        get;
    }

    /// <summary>Names the edge requiring a native checkpoint, or null for local settlement.</summary>
    public string? Signal
    {
        get;
    }

    /// <summary>Identifies this exact evaluation across worker restarts.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Holds the unchanged source until confirmation, or a complete local result when no wake is needed.</summary>
    public TimedTaskSnapshot Snapshot
    {
        get;
    }

    /// <summary>Stores prevalidated entry clocks privately until the provider confirms the requested assignment.</summary>
    internal ImmutableArray<TimedTaskClock> EntryTimers
    {
        get; init;
    } = [];

    /// <summary>Preserves the exact checked input until native confirmation.</summary>
    internal TimedTaskInput Input
    {
        get;
    }
}
