using System.Collections.Frozen;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Identifies one validated release and its service-free state machine.</summary>
public sealed class WorkflowPlan
{
    /// <summary>Freezes a linked graph for use by a simulator.</summary>
    /// <param name="releaseId">Name of the selected release family.</param>
    /// <param name="releaseVersion">Selected revision within that family.</param>
    /// <param name="machineId">Name of the referenced machine.</param>
    /// <param name="machineVersion">Exact revision used by this release.</param>
    /// <param name="digest">Canonical release digest in lowercase hexadecimal.</param>
    /// <param name="machineDigest">Canonical machine digest independent of release identity.</param>
    /// <param name="start">Name of the first state to enter.</param>
    /// <param name="states">All reachable states indexed by their authored names.</param>
    internal WorkflowPlan(string releaseId, int releaseVersion, string machineId, int machineVersion,
        string digest, string machineDigest, string start, IReadOnlyDictionary<string, WorkflowState> states)
    {
        ReleaseId = releaseId;
        ReleaseVersion = releaseVersion;
        MachineId = machineId;
        MachineVersion = machineVersion;
        Digest = digest;
        MachineDigest = machineDigest;
        Start = start;
        States = states.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>Names the selected release family independently of its machine.</summary>
    public string ReleaseId
    {
        get;
    }

    /// <summary>Identifies the selected positive release revision.</summary>
    public int ReleaseVersion
    {
        get;
    }

    /// <summary>Names the machine selected by the release.</summary>
    public string MachineId
    {
        get;
    }

    /// <summary>Identifies the exact revision of the machine.</summary>
    public int MachineVersion
    {
        get;
    }

    /// <summary>Gives the lowercase SHA-256 of the canonical release and dependencies.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Gives the lowercase SHA-256 of the canonical machine shared by compatible releases.</summary>
    public string MachineDigest
    {
        get;
    }

    /// <summary>Names the initial state in <see cref="States"/>.</summary>
    public string Start
    {
        get;
    }

    /// <summary>Indexes the immutable graph by case-sensitive state name.</summary>
    public IReadOnlyDictionary<string, WorkflowState> States
    {
        get;
    }
}

/// <summary>Describes a named wait with signal edges or an explicit terminal state.</summary>
public sealed class WorkflowState
{
    /// <summary>Freezes the signal destinations for a validated state.</summary>
    /// <param name="transitions">Outgoing edges, empty only for a terminal state.</param>
    internal WorkflowState(IReadOnlyDictionary<string, string> transitions)
    {
        Transitions = transitions.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>Indicates that reaching this state completes the machine.</summary>
    public bool IsTerminal => Transitions.Count == 0;

    /// <summary>Maps each allowed signal to its destination using case-sensitive names.</summary>
    public IReadOnlyDictionary<string, string> Transitions
    {
        get;
    }
}
