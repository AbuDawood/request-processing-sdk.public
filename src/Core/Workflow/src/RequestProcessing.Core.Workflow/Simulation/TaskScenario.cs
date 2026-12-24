using System.Collections.Immutable;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.HumanTasks;

namespace RequestProcessing.Core.Workflow.Simulation;

/// <summary>Identifies the exact simulation selected independently by the host.</summary>
/// <param name="Release">Semantic graph digest.</param>
/// <param name="Manifest">Pinned host.</param>
/// <param name="Policy">Task policy digest.</param>
/// <param name="Definition">Native translation identity.</param>
/// <param name="Version">Opaque executable version.</param>
public sealed record TaskPins(string Release, HostManifestRef Manifest, string Policy, string Definition, string Version);

/// <summary>Declares one synthetic service version.</summary>
/// <param name="Producer">Exact capability.</param>
/// <param name="Contract">Installed typed metadata.</param>
public sealed record TaskScript(CapabilityRef Producer, ServiceContract Contract);

/// <summary>Supplies one resolver answer in invocation order.</summary>
/// <param name="Outcome">Named result.</param>
/// <param name="Assignment">Authority evidence.</param>
public sealed record ResolverAnswer(string Outcome, AssignmentEvidence Assignment);

/// <summary>Represents authority at one scripted point in time.</summary>
/// <param name="Actor">Synthetic actor handle.</param>
/// <param name="Target">Assigned user or candidate pool.</param>
/// <param name="Actions">Current named grants.</param>
/// <param name="ReadReceipt">Right to inspect the actor's original decision.</param>
public sealed record TaskGrant(string Actor, string Target, ImmutableArray<string> Actions, bool ReadReceipt = true);

/// <summary>Supplies one conditional owner behavior in invocation order.</summary>
/// <param name="Refuse">Return a definitive refusal.</param>
/// <param name="LoseReply">Hide the acknowledgement after commit.</param>
/// <param name="HideReceipt">Make direct receipt lookup unavailable.</param>
public sealed record OwnerBehavior(bool Refuse = false, bool LoseReply = false, bool HideReceipt = false)
{
    /// <summary>Overrides only the simulated notification header to exercise delayed or conflicting delivery.</summary>
    public TaskFact? Notification
    {
        get; init;
    }
}

/// <summary>Provides immutable inputs for a single private host, with no service callbacks.</summary>
/// <param name="Expected">Independently selected pins.</param>
/// <param name="Subject">Opaque subject excluded from self-review.</param>
/// <param name="OwnerRevision">Starting owner revision.</param>
/// <param name="Scripts">Installed synthetic services.</param>
/// <param name="Answers">Resolver answers in request order.</param>
/// <param name="Access">Successive access snapshots, empty snapshots deny access.</param>
/// <param name="Decisions">Owner behavior for each authorized invocation.</param>
/// <param name="Facts">Preinstalled external messages.</param>
/// <param name="MissingSubscription">Simulate an absent subscription during the initial proof.</param>
public sealed record TaskScenario(TaskPins Expected, string Subject, long OwnerRevision, ImmutableArray<TaskScript> Scripts,
    ImmutableArray<ResolverAnswer> Answers, ImmutableArray<ImmutableArray<TaskGrant>> Access,
    ImmutableArray<OwnerBehavior> Decisions, ImmutableArray<TaskFact> Facts, bool MissingSubscription = false);
