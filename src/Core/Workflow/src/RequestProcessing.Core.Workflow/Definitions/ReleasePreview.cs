using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Locates one enabled transition in the exact reviewed document.</summary>
/// <param name="State">Source state.</param>
/// <param name="Input">Signal or timer responsible for this edge.</param>
/// <param name="Target">Linked destination state.</param>
/// <param name="Path">JSON Pointer into the original JSON or YAML document.</param>
public sealed record PreviewEdge(string State, string Input, string Target, string Path);

/// <summary>Reports static linking and deployment readiness without executing, publishing or selecting a release.</summary>
public sealed class ReleasePreview
{
    private ReleasePreview(DraftRecord draft, IReadOnlyList<WorkflowDiagnostic> diagnostics,
        WorkflowPlan? graph, VerifiedTimedPlan? timed, DeploymentPin? deployment)
    {
        Draft = draft;
        Diagnostics = diagnostics.ToImmutableArray();
        Graph = graph;
        Timed = timed;
        Edges = graph == null ? [] : Describe(graph, timed);
        if (graph == null || deployment is not { Target: not null, Manifest: not null, Executable: not null })
        {
            return;
        }

        try
        {
            deployment.Validate();
            var manifest = deployment.Manifest;
            _ = new CapabilityRef(manifest.Id, manifest.Version, manifest.Digest);
        }
        catch (BindingFailure)
        {
            return;
        }
        if (deployment.Target != draft.Edit.Key || deployment.Manifest.Scope != draft.Edit.Scope ||
            deployment.ReleaseDigest != graph.Digest || timed != null && deployment.Manifest != timed.Manifest.Reference)
        {
            return;
        }
        Timed = timed?.WithDeployment(deployment);
        Deployment = deployment;
        ReviewDigest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1,
            Compiler = typeof(WorkflowCompiler).Module.ModuleVersionId,
            draft.Edit.Scope,
            draft.Edit.Key,
            draft.Edit.ChangeId,
            draft.Edit.Format,
            draft.Revision,
            draft.SourceDigest,
            graph.MachineDigest,
            graph.Digest,
            Deployment,
            Owner = timed?.Owner,
            Producer = timed?.Producer
        })));
    }

    /// <summary>Gets the exact persisted revision used for this review.</summary>
    public DraftRecord Draft
    {
        get;
    }

    /// <summary>Gets diagnostic locations for the selected profile. An empty set alone does not authorize publication.</summary>
    public ImmutableArray<WorkflowDiagnostic> Diagnostics
    {
        get;
    }

    /// <summary>Gets the checked graph including terminal nodes, or null when validation failed.</summary>
    public WorkflowPlan? Graph
    {
        get;
    }

    /// <summary>Gets the pinned host links, policy and active clocks when reviewing a timed profile.</summary>
    public VerifiedTimedPlan? Timed
    {
        get;
    }

    /// <summary>Gets enabled edges in ordinal order. Request-only timers remain in the timed profile.</summary>
    public ImmutableArray<PreviewEdge> Edges
    {
        get;
    }

    /// <summary>Gets the matching deployment, or null when the reviewed source has no eligible installation.</summary>
    public DeploymentPin? Deployment
    {
        get;
    }

    /// <summary>Gets the exact approval fingerprint when a matching deployment exists. It conveys no authority.</summary>
    public string? ReviewDigest
    {
        get;
    }

    /// <summary>Indicates that a simulator can attempt the graph. No execution has been observed by this preview.</summary>
    public bool CanSimulate => Graph != null;

    /// <summary>Builds a deterministic edge list from a linked graph without guessing any execution result.</summary>
    /// <param name="graph">Checked service-free graph or the graph on the supplied task.</param>
    /// <param name="timed">Exact timed release, needed for links to expanded timer and task fields.</param>
    /// <returns>Every enabled transition and its source location.</returns>
    public static ImmutableArray<PreviewEdge> Describe(WorkflowPlan graph, VerifiedTimedPlan? timed = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (timed != null && timed.Graph != graph)
        {
            throw new ReleaseFailure("review-mismatch");
        }
        return graph.States.OrderBy(x => x.Key, StringComparer.Ordinal).SelectMany(state =>
            state.Value.Transitions.OrderBy(x => x.Key, StringComparer.Ordinal).Select(edge =>
                new PreviewEdge(state.Key, edge.Key, edge.Value,
                    timed?.Task.Sources.GetValueOrDefault((state.Key, edge.Key))
                        ?? $"/machine/states/{state.Key}/when/{edge.Key}"))).ToImmutableArray();
    }

    /// <summary>Compiles the selected draft against the current trusted deployment and exact dependency policy.</summary>
    /// <param name="draft">The saved source to inspect.</param>
    /// <param name="installation">The current host installation, or null for service-free static editing.</param>
    /// <returns>Source diagnostics or a linked preview with separate simulation and publication readiness.</returns>
    internal static ReleasePreview Compile(DraftRecord draft, ReviewInstallation? installation)
    {
        var edit = draft.Edit;
        var pin = installation?.Deployment;
        WorkflowPlan? graph;
        VerifiedTimedPlan? timed = null;
        if (installation?.Timing is { } dependencies)
        {
            var errors = TaskSimulationPlan.Prepare(edit.Source, edit.Format, dependencies.Bindings,
                dependencies.Policy, dependencies.Registry, out var plan);
            if (plan == null || errors.Count != 0)
            {
                return new(draft, errors, null, null, null);
            }
            timed = VerifiedTimedPlan.Prepare(plan, dependencies.Registry, dependencies.Owner, dependencies.Producer);
            if (timed.Manifest.Route.Scope != edit.Scope)
            {
                throw new ReleaseFailure("review-mismatch");
            }
            graph = timed.Graph;
        }
        else
        {
            var compilation = new WorkflowCompiler().Compile(edit.Source, edit.Format);
            graph = compilation.Plan;
            if (graph == null)
            {
                return new(draft, compilation.Diagnostics, null, null, null);
            }
        }
        if (edit.Key != new ReleaseKey(graph.ReleaseId, graph.ReleaseVersion))
        {
            throw new ReleaseFailure("draft-key-mismatch");
        }
        return new(draft, [], graph, timed, pin);
    }
}
