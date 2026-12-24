using System.Collections.Immutable;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Timers;

namespace RequestProcessing.Core.Workflow.HumanTasks;

/// <summary>Associates the scripted operation contracts with the approved task profile.</summary>
/// <param name="Manifest">Exact host metadata the policy was written for.</param>
/// <param name="Assignments">Resolver outcome to target kind.</param>
/// <param name="Actions">Interactive action to owner outcome.</param>
/// <param name="Enabled">Actions the release permits.</param>
/// <param name="Inbound">Allowed external input sources and expected producer.</param>
/// <param name="PoolPolicy">Approved pool rule when the resolver can assign a pool.</param>
public sealed record TaskPolicy(HostManifestRef Manifest, ImmutableArray<TaskMapping> Assignments,
    ImmutableArray<TaskMapping> Actions, ImmutableArray<string> Enabled, ImmutableArray<FactRule> Inbound,
    CapabilityRef? PoolPolicy)
{
    /// <summary>Provides independent clock and action restrictions when the timed profile is installed.</summary>
    public TimedTaskPolicy? Timing
    {
        get; init;
    }

    /// <summary>Identifies this authority policy separately from the authored release.</summary>
    public string Digest => Timing == null ? LegacyDigest : WorkflowDataCodec.DescriptorDigest(new Dictionary<string, object?>
    {
        ["base"] = LegacyDigest,
        ["timers"] = Timing.Timers.ToDictionary(x => x.Name, x => (object?)x.Digest),
        ["reasonLimit"] = Timing.RejectReasonMax,
        ["return"] = Timing.AllowReturn
    });

    private string LegacyDigest => WorkflowDataCodec.DescriptorDigest(new Dictionary<string, object?>
    {
        ["manifest"] = Manifest.Digest,
        ["assignments"] = Assignments.ToDictionary(x => x.Name, x => (object?)x.Value),
        ["actions"] = Actions.ToDictionary(x => x.Name, x => (object?)x.Value),
        ["enabled"] = Enabled.ToDictionary(x => x, _ => (object?)true),
        ["pool"] = PoolPolicy?.Digest,
        ["inbound"] = Inbound.GroupBy(x => x.State).ToDictionary(g => g.Key,
            g => (object?)g.ToDictionary(x => x.Name, x => (object?)new Dictionary<string, object?>
            {
                ["producer"] = x.Producer.Digest,
                ["id"] = x.Producer.Id,
                ["version"] = x.Producer.Version,
                ["kind"] = x.Kind.ToString()
            }))
    });
}

/// <summary>Pins the enabled clocks and owner restrictions independently of the submitted release.</summary>
/// <param name="Timers">Approved occurrences with the exact clock rules and request bindings.</param>
/// <param name="RejectReasonMax">Largest rejection reason allowed by the owner.</param>
/// <param name="AllowReturn">Whether the current release permits a return for correction.</param>
public sealed record TimedTaskPolicy(ImmutableArray<WorkflowTimer> Timers, int RejectReasonMax, bool AllowReturn);

/// <summary>Maps a declared name to an exact result or target kind.</summary>
/// <param name="Name">Resolver outcome or command action.</param>
/// <param name="Value">Assignment kind or owner outcome.</param>
public sealed record TaskMapping(string Name, string Value);

/// <summary>Permits one incoming fact on a specific graph state.</summary>
/// <param name="State">Allowed source state.</param>
/// <param name="Name">Authored input.</param>
/// <param name="Producer">Trusted authority.</param>
/// <param name="Kind">Required evidence type.</param>
public sealed record FactRule(string State, string Name, CapabilityRef Producer, FactKind Kind);
