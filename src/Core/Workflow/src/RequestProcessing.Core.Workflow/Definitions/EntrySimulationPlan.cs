using System.Collections.Frozen;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Freezes a checked, single-request graph for isolated execution only. Confers no deployment rights.</summary>
public sealed class EntrySimulationPlan
{
    private EntrySimulationPlan(JsonElement document, IReadOnlyDictionary<string, WorkflowState> states,
        BindingPlan metadata, HostManifest manifest)
    {
        Bindings = metadata;
        Manifest = manifest;
        var machine = document.GetProperty("machine");
        Start = machine.GetProperty("start").GetString()!;
        States = states.ToFrozenDictionary(StringComparer.Ordinal);
        RequestState = machine.GetProperty("states").EnumerateObject()
            .Single(item => item.Value.TryGetProperty("request", out _)).Name;
        Slot = metadata.Required.Keys.Single();
        Digest = WorkflowDataCodec.Hash(EncodeGraph(document, Contract.Reference, Producer, null).Graph);
    }

    /// <summary>Encodes the checked entry graph independently of its host route and publication receipt.</summary>
    /// <param name="document">Validated single-entry source.</param>
    /// <param name="contract">Exact typed service contract.</param>
    /// <param name="binding">Reviewed implementation identity.</param>
    /// <param name="policy">Required delivery policy for durable entries, absent for simulation.</param>
    /// <returns>Canonical release bytes and the independent machine identity.</returns>
    internal static (byte[] Graph, string MachineDigest) EncodeGraph(JsonElement document,
        CapabilityRef contract, CapabilityRef binding, CapabilityRef? policy)
    {
        var machine = DescribeObject(document.GetProperty("machine"));
        var dependencies = new Dictionary<string, object?>
        {
            [FormattableString.Invariant($"contract/{contract.Id}@{contract.Version}")] = contract.Digest,
            [FormattableString.Invariant($"binding/{binding.Id}@{binding.Version}")] = binding.Digest
        };
        if (policy is not null)
        {
            dependencies.Add(FormattableString.Invariant($"policy/{policy.Id}@{policy.Version}"), policy.Digest);
        }
        var graph = WorkflowDataCodec.Canonical(new Dictionary<string, object?>
        {
            ["language"] = document.GetProperty("language").GetString(),
            ["machine"] = machine,
            ["release"] = Describe(document.GetProperty("releases")[0]),
            ["dependencies"] = dependencies
        });
        return (graph, WorkflowDataCodec.DescriptorDigest(machine));
    }

    /// <summary>Identifies the reviewed graph and referenced immutable dependencies independently of host policy.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Specifies the independent host policy and service links for scoped resolution.</summary>
    public BindingPlan Bindings
    {
        get;
    }

    /// <summary>Identifies the complete reviewed host environment and selection.</summary>
    public HostManifest Manifest
    {
        get;
    }

    /// <summary>Names the state that receives the initial native pointer.</summary>
    public string Start
    {
        get;
    }

    /// <summary>Contains the immutable transitions. Only the request state's keys denote service outcomes.</summary>
    public IReadOnlyDictionary<string, WorkflowState> States
    {
        get;
    }

    /// <summary>Names the only state that issues a request instead of accepting editor signals.</summary>
    public string RequestState
    {
        get;
    }

    /// <summary>Names the exact capability slot at the authored request site.</summary>
    public string Slot
    {
        get;
    }

    /// <summary>Describes the trusted input and named result readers.</summary>
    public ServiceContract Contract => Bindings.Required[Slot];

    /// <summary>Identifies the only implementation authorized to return this operation's answer.</summary>
    public CapabilityRef Producer => Bindings.Links[Slot].Binding;

    /// <summary>Checks a complete entry source with the authoring validator before creating simulation evidence.</summary>
    /// <param name="source">One workflow document.</param>
    /// <param name="format">The source syntax, json or yaml.</param>
    /// <param name="metadata">Independent requirements, selection and approved binding.</param>
    /// <param name="registry">Host metadata to check without service resolution.</param>
    /// <param name="plan">The checked plan, or null on any diagnostic.</param>
    /// <returns>The same ordered diagnostics as the offline entry validator.</returns>
    public static IReadOnlyList<WorkflowDiagnostic> Prepare(string source, string format, BindingPlan metadata,
        ServiceRegistry registry, out EntrySimulationPlan? plan)
    {
        EntrySimulationPlan? prepared = null;
        var diagnostics = new EntryOperationValidator(registry).Inspect(source, format, metadata,
            (document, states) => prepared = new EntrySimulationPlan(document, states, metadata,
                new BindingValidator(registry).Check(metadata)));
        plan = prepared;
        return diagnostics;
    }

    /// <summary>Checks a private script registry against the original policy, schemas and local types before execution.</summary>
    /// <param name="registry">The simulation host's actual registrations.</param>
    public void Verify(ServiceRegistry registry) =>
        new BindingValidator(registry).Check(Bindings).Verify(Manifest.Reference);

    // The shared entry review admits only ASCII names and these scalar and map forms.
    private static Dictionary<string, object?> DescribeObject(JsonElement value) =>
        value.EnumerateObject().ToDictionary(p => p.Name, p => (object?)Describe(p.Value), StringComparer.Ordinal);

    private static object Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => DescribeObject(value),
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.GetInt32(),
        JsonValueKind.True => true,
        _ => throw new InvalidOperationException("Unsupported entry descriptor.")
    };
}
