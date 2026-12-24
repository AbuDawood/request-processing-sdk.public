using System.Collections.Frozen;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Timers;

namespace RequestProcessing.Core.Workflow.Definitions;

/// <summary>Pins one checked task graph for isolated simulation or a verified timed publication.</summary>
public sealed class TaskSimulationPlan
{
    private TaskSimulationPlan(JsonElement document, BindingPlan bindings, TaskPolicy policy, HostManifest manifest,
        TaskPlanValidator review, string source, string format, JsonElement release)
    {
        Source = source;
        Format = format;
        Timers = (policy.Timing?.Timers ?? []).ToFrozenDictionary(x => x.Name, StringComparer.Ordinal);
        var machine = document.GetProperty("machine");
        Start = machine.GetProperty("start").GetString()!;
        var task = machine.GetProperty("tasks").EnumerateObject().Single();
        Key = task.Name;
        Resolver = task.Value.GetProperty("resolve").GetString()!;
        Authorization = task.Value.GetProperty("authorize").GetString()!;
        Command = task.Value.GetProperty("request").GetString()!;
        Bindings = bindings;
        Policy = policy;
        Manifest = manifest;
        States = review.States.ToFrozenDictionary(StringComparer.Ordinal);
        Sites = review.Sites.ToFrozenDictionary(StringComparer.Ordinal);
        Sources = review.Sources.ToFrozenDictionary();
        var dependencies = new Dictionary<string, object?>();
        foreach (var slot in bindings.Required.Keys)
        {
            var contract = bindings.Required[slot].Reference;
            var link = bindings.Links[slot];
            dependencies[Reference("contract", contract)] = contract.Digest;
            dependencies[Reference("binding", link.Binding)] = link.Binding.Digest;
            foreach (var parameter in link.Parameters.Values)
            {
                dependencies[Reference("parameter", parameter)] = parameter.Digest;
            }
        }
        if (policy.Timing != null)
        {
            dependencies["policy"] = policy.Digest;
        }
        Digest = WorkflowDataCodec.DescriptorDigest(new Dictionary<string, object?>
        {
            ["format"] = policy.Timing == null ? "task/1" : "timed-task/1",
            ["source"] = policy.Timing == null ? Describe(document) : new Dictionary<string, object?>
            {
                ["language"] = Describe(document.GetProperty("language")),
                ["machine"] = Describe(machine),
                ["release"] = Describe(release)
            },
            ["dependencies"] = dependencies
        });
        Graph = new WorkflowPlan(release.GetProperty("id").GetString()!, release.GetProperty("version").GetInt32(),
            machine.GetProperty("id").GetString()!, machine.GetProperty("version").GetInt32(), Digest,
            ReleaseDigest.Compute(document).Machine, Start, States);
    }

    /// <summary>Provides the exact authored source for retained installation checks.</summary>
    public string Source
    {
        get;
    }

    /// <summary>Records the source syntax used during validation.</summary>
    public string Format
    {
        get;
    }

    /// <summary>Supplies the verified transition graph to the configured native provider.</summary>
    public WorkflowPlan Graph
    {
        get;
    }

    /// <summary>Indexes only enabled timers by the exact authored name.</summary>
    public IReadOnlyDictionary<string, WorkflowTimer> Timers
    {
        get;
    }

    private static string Reference(string kind, CapabilityRef item) =>
        FormattableString.Invariant($"{kind}/{item.Id}@{item.Version}");

    private static object? Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(p => p.Name, p => Describe(p.Value)),
        JsonValueKind.Array => value.EnumerateArray().Select((item, index) =>
            KeyValuePair.Create(index.ToString(System.Globalization.CultureInfo.InvariantCulture), Describe(item))).ToDictionary(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetInt32(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new InvalidOperationException("Unsupported task metadata.")
    };

    /// <summary>Identifies the exact authored release with all referenced dependencies.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Names the initial native step.</summary>
    public string Start
    {
        get;
    }

    /// <summary>Identifies the sole task definition.</summary>
    public string Key
    {
        get;
    }

    /// <summary>Names the assignment request slot.</summary>
    public string Resolver
    {
        get;
    }

    /// <summary>Names the eligibility policy slot.</summary>
    public string Authorization
    {
        get;
    }

    /// <summary>Names the interactive owner slot.</summary>
    public string Command
    {
        get;
    }

    /// <summary>Provides the reviewed typed requirements and exact links.</summary>
    public BindingPlan Bindings
    {
        get;
    }

    /// <summary>Describes the independently approved host.</summary>
    public HostManifest Manifest
    {
        get;
    }

    /// <summary>Defines fixture authority and action restrictions.</summary>
    public TaskPolicy Policy
    {
        get;
    }

    /// <summary>Exposes expanded edges for native translation.</summary>
    public IReadOnlyDictionary<string, WorkflowState> States
    {
        get;
    }

    /// <summary>Identifies task states and their resolution or action requirements.</summary>
    public IReadOnlyDictionary<string, TaskSite> Sites
    {
        get;
    }

    /// <summary>Preserves authored edge locations including interrupt origins.</summary>
    public IReadOnlyDictionary<(string State, string Input), string> Sources
    {
        get;
    }

    /// <summary>Validates a single release without resolving services or starting an engine.</summary>
    /// <param name="source">Authored source text.</param>
    /// <param name="format">Either json or yaml.</param>
    /// <param name="bindings">Trusted host proposal.</param>
    /// <param name="policy">Independent task declarations.</param>
    /// <param name="registry">Available service metadata.</param>
    /// <param name="plan">Frozen graph on success, otherwise null.</param>
    /// <returns>Located diagnostics in source path order.</returns>
    public static IReadOnlyList<WorkflowDiagnostic> Prepare(string source, string format, BindingPlan bindings,
        TaskPolicy policy, ServiceRegistry registry, out TaskSimulationPlan? plan)
    {
        plan = null;
        var reader = new WorkflowDocumentReader();
        var index = 0;
        try
        {
            var document = reader.Read(source, format);
            if (policy.Timing == null)
            {
                WorkflowValidator.SingleRelease(document, reader, entry: true);
            }
            else
            {
                WorkflowValidator.CheckShape(document, reader, entry: true);
                var target = bindings.Selection.Target;
                var matches = document.GetProperty("releases").EnumerateArray().Select((item, i) => (item, i))
                    .Where(x => x.item.GetProperty("id").GetString() == target.Id &&
                        x.item.GetProperty("version").GetInt32() == target.Version).ToArray();
                if (matches.Length == 0)
                {
                    throw reader.Error("invalid-binding", "/releases", "The selected release is missing.",
                        "Declare the selected release and version.");
                }
                if (matches.Length > 1)
                {
                    throw reader.Error("duplicate-release", FormattableString.Invariant($"/releases/{matches[1].i}/version"),
                        "The selected release is ambiguous.", "Use a unique version for each release with this identity.");
                }
                index = matches[0].i;
            }
            var release = document.GetProperty("releases")[index];
            if (policy.Assignments.IsDefaultOrEmpty || policy.Actions.IsDefaultOrEmpty || policy.Enabled.IsDefaultOrEmpty
                || policy.Inbound.IsDefault || policy.Assignments.Concat(policy.Actions).Any(x => x is null)
                || policy.Inbound.Any(x => x is null || x.Producer is null))
            {
                throw new BindingFailure("invalid-policy", "/task");
            }
            foreach (var mapping in policy.Assignments.Concat(policy.Actions))
            {
                CapabilityRef.Name(mapping.Name);
                CapabilityRef.Name(mapping.Value);
            }
            var manifest = new BindingValidator(registry).Check(bindings);
            manifest.Verify(policy.Manifest);
            var review = new TaskPlanValidator(reader, bindings, policy, FormattableString.Invariant($"/releases/{index}"));
            var errors = review.Check(document.GetProperty("machine"), release);
            if (errors.Count == 0)
            {
                plan = new TaskSimulationPlan(document, bindings, policy, manifest, review, source, format, release);
            }
            return errors;
        }
        catch (WorkflowSourceException error)
        {
            return [error.Diagnostic];
        }
        catch (BindingFailure error)
        {
            return [reader.Error(error.Code, FormattableString.Invariant($"/releases/{index}/bind"),
                "Task metadata conflicts with the host.",
                "Restore the exact policy and all enabled service descriptors.").Diagnostic];
        }
    }

    /// <summary>Rechecks the actual private registry before launch.</summary>
    /// <param name="registry">Installed synthetic service metadata.</param>
    public void Verify(ServiceRegistry registry) => new BindingValidator(registry).Check(Bindings).Verify(Manifest.Reference);
}

/// <summary>Describes one state that preserves the current activation.</summary>
/// <param name="Resolve">Whether entry requests an assignment.</param>
/// <param name="Kind">Required target kind, absent when interaction is suspended.</param>
public sealed record TaskSite(bool Resolve, string? Kind);
