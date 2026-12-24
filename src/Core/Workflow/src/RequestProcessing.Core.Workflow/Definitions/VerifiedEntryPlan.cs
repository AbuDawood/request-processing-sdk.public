using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Holds the single verified entry wait and its policy-bound release graph.</summary>
public sealed class VerifiedEntryPlan
{
    /// <summary>Projects an already verified reader-two source without recomputing a simulation digest.</summary>
    /// <param name="machine">Validated machine declaration.</param>
    /// <param name="states">Checked state transitions from the same source.</param>
    /// <param name="digest">Canonical release digest including the policy.</param>
    /// <param name="machineDigest">Original graph revision digest.</param>
    /// <param name="profile">Checked installation for this historical release.</param>
    internal VerifiedEntryPlan(JsonElement machine, IReadOnlyDictionary<string, WorkflowState> states,
        string digest, string machineDigest, LocalEntryProfile profile)
    {
        var start = machine.GetProperty("start").GetString()!;
        var entry = machine.GetProperty("states").GetProperty(start);
        if (!entry.TryGetProperty("request", out var request) || request.GetString() != profile.Descriptor.Slot ||
            states[start].Transitions.Count != 1 || !states[start].Transitions.TryGetValue(profile.Outcome, out var next) ||
            !states[next].IsTerminal)
        {
            throw new ReleaseFailure("unsupported-entry");
        }

        Profile = profile;
        Graph = new WorkflowPlan(Manifest.Target.Id, Manifest.Target.Version, machine.GetProperty("id").GetString()!,
            machine.GetProperty("version").GetInt32(), digest, machineDigest, start, states);
    }

    /// <summary>Supplies the exact reachable transitions and policy-bound release identity.</summary>
    public WorkflowPlan Graph
    {
        get;
    }

    /// <summary>Supplies the installation used to reconstruct this plan.</summary>
    public LocalEntryProfile Profile
    {
        get;
    }

    /// <summary>Identifies the independently installed host selection.</summary>
    public HostManifest Manifest => Profile.Manifest;

    /// <summary>Supplies the original typed operation and delivery terms.</summary>
    public EntryBindingDescriptor Descriptor => Profile.Descriptor;

    /// <summary>Names the sole authorized edge to the terminal state.</summary>
    public string Outcome => Profile.Outcome;

    /// <summary>Indicates that only the enlisted command path may authorize this operation.</summary>
    public bool IsCommand => Profile.IsCommand;

    /// <summary>Names the sole request state, which must be the start.</summary>
    public string RequestState => Graph.Start;

    /// <summary>Names the sole installed slot used by this request.</summary>
    public string Slot => Descriptor.Slot;
}
