using RequestProcessing.Core.Workflow.Releases;
using System.Collections.Immutable;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Operations;

namespace RequestProcessing.Core.Workflow.Simulation;

/// <summary>Identifies the reviewed graph, environment and private executable independently of script data.</summary>
/// <param name="ReleaseDigest">Canonical definition and dependency digest.</param>
/// <param name="Manifest">Trusted host policy and scoped selection reference.</param>
/// <param name="DefinitionId">Exact adapter definition identity including native translation versions.</param>
/// <param name="DefinitionVersion">Exact nonempty registration version supplied by the provider.</param>
public sealed record EntryPins(string ReleaseDigest, HostManifestRef Manifest, string DefinitionId, string DefinitionVersion)
{
    /// <summary>Retains the exact ordinal version across construction, deserialization and record copies.</summary>
    public string DefinitionVersion
    {
        get;
        init => field = ExecutableRef.RequireVersion(value);
    } = ExecutableRef.RequireVersion(DefinitionVersion);
}

/// <summary>Describes a synthetic implementation with ordered, typed answers and no external service factory.</summary>
/// <param name="Producer">Exact version and semantic digest of this script's binding.</param>
/// <param name="Contract">Input and named result readers supplied by this implementation.</param>
/// <param name="Answers">One answer per invocation. Exhaustion leaves the next operation waiting.</param>
/// <param name="LoseFirstAcknowledgement">Withhold the first reply after recording it for local reconciliation.</param>
public sealed record EntryScript(CapabilityRef Producer, ServiceContract Contract,
    ImmutableArray<EntryOperationResult> Answers, bool LoseFirstAcknowledgement = false);

/// <summary>Supplies the independently expected pins, synthetic input and isolated service catalogue for one run.</summary>
/// <typeparam name="T">Declared operation input type.</typeparam>
/// <param name="Expected">Pins reviewed before the host starts.</param>
/// <param name="Input">Captured input reused across visits in this scenario.</param>
/// <param name="Scripts">Private synthetic services available to this scenario only.</param>
public sealed record EntryScenario<T>(EntryPins Expected, WorkflowPayload<T> Input, ImmutableArray<EntryScript> Scripts);
