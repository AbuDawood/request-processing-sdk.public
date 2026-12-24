using System.Collections.Frozen;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using WorkflowCore.Models;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Translation;

/// <summary>Translates one linked release to a versioned, provider-owned graph.</summary>
internal static class NativeDefinitionBuilder
{
    /// <summary>Assigns native step numbers, binds each allowed signal and records the translation identity.</summary>
    /// <param name="plan">Immutable release whose references and graph have already been validated.</param>
    /// <returns>The native definition and the neutral source map for this translation.</returns>
    internal static (WorkflowDefinition Definition, SimulationEvidence Evidence) Build(WorkflowPlan plan) =>
        Translate(plan.States, plan.Start, plan.Digest, plan.ReleaseId, plan.ReleaseVersion);

    /// <summary>Translates the request site to a private operation wait and pins its native graph.</summary>
    /// <param name="plan">Validated entry profile with a frozen host manifest.</param>
    /// <returns>The private definition and its versioned source map.</returns>
    internal static (WorkflowDefinition Definition, SimulationEvidence Evidence) Build(EntrySimulationPlan plan) =>
        Translate(plan.States, plan.Start, plan.Digest, plan.Manifest.Target.Id, plan.Manifest.Target.Version, plan);

    /// <summary>Registers the verified initial request with a durable result step and distinct translation identity.</summary>
    /// <param name="plan">Policy-bound graph from the explicitly installed entry profile.</param>
    /// <returns>The private entry definition and its source map under the published release digest.</returns>
    internal static (WorkflowDefinition Definition, SimulationEvidence Evidence) Build(VerifiedEntryPlan plan) =>
        Translate(plan.Graph.States, plan.Graph.Start, plan.Graph.Digest, plan.Graph.ReleaseId,
            plan.Graph.ReleaseVersion, local: plan);

    /// <summary>Maps the selected timed graph to authenticated signal waits, without scheduling native delays.</summary>
    /// <param name="plan">Verified task, policy, active dependencies and admission authority.</param>
    /// <returns>The private graph and mapping evidence for this deployment.</returns>
    internal static (WorkflowDefinition Definition, SimulationEvidence Evidence) Build(VerifiedTimedPlan plan) =>
        Translate(plan.Graph.States, plan.Graph.Start, plan.Graph.Digest, plan.Graph.ReleaseId,
            plan.Graph.ReleaseVersion, timed: plan);

    /// <summary>Translates the private task profile with its own pinned policy and executable identity.</summary>
    /// <param name="plan">Checked task release and expanded inputs.</param>
    /// <returns>Native graph and evidence for this release.</returns>
    internal static (WorkflowDefinition Definition, SimulationEvidence Evidence) Build(TaskSimulationPlan plan) =>
        Translate(plan.States, plan.Start, plan.Digest, plan.Manifest.Target.Id, plan.Manifest.Target.Version, task: plan);

    private static (WorkflowDefinition Definition, SimulationEvidence Evidence) Translate(
        IReadOnlyDictionary<string, WorkflowState> states, string start, string digest, string releaseId,
        int releaseVersion, EntrySimulationPlan? entry = null, TaskSimulationPlan? task = null,
        VerifiedEntryPlan? local = null, VerifiedTimedPlan? timed = null)
    {
        var compiler = VersionOf(typeof(WorkflowCompiler));
        var adapter = VersionOf(typeof(NativeDefinitionBuilder));
        var engine = VersionOf(typeof(WorkflowDefinition));
        // Workflow Core enters step zero. Resolve all numbers before wiring forward edges and loops.
        var names = states.Keys.OrderBy(name => name != start).ThenBy(name => name, StringComparer.Ordinal).ToArray();
        var steps = names.Select((name, index) => (name, index))
            .ToFrozenDictionary(item => item.name, item => item.index, StringComparer.Ordinal);
        var identity = new StringBuilder($"{digest}\n{compiler}\n{adapter}\n{engine}");
        if (entry is not null || task is not null || local is not null || timed is not null)
        {
            identity.Append(timed is not null ? $"\ntimed/1\n{timed.Manifest.Reference.Digest}\n{timed.Task.Policy.Digest}"
                : local is not null ? $"\nlocal-entry/1\n{local.Manifest.Reference.Digest}\n{local.RequestState}\n{local.Slot}"
                : entry is not null ? $"\nentry/1\n{entry.Manifest.Reference.Digest}\n{entry.RequestState}"
                : $"\ntask/1\n{task!.Manifest.Reference.Digest}\n{task.Policy.Digest}");
            foreach (var name in names)
            {
                identity.Append(FormattableString.Invariant($"\n{steps[name]}:{name}"));
                foreach (var edge in states[name].Transitions.OrderBy(edge => edge.Key, StringComparer.Ordinal))
                {
                    identity.Append(FormattableString.Invariant($"\n{edge.Key}=>{steps[edge.Value]}"));
                }
            }
        }

        var definition = new WorkflowDefinition
        {
            Id = (timed is not null ? "timed-" : local is null ? "simulation-" : "local-entry-") +
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString()))),
            // Each digest-derived private ID starts a separate registration series.
            Version = 1,
            Steps = new WorkflowStepCollection(),
            DataType = typeof(object),
            DefaultErrorBehavior = WorkflowErrorHandling.Terminate
        };

        foreach (var name in names)
        {
            WorkflowStep step = name == local?.RequestState ? new WorkflowStep<EntryOperationStep.Durable>()
                : task is not null ? new WorkflowStep<HumanTaskStep>()
                : name == entry?.RequestState ? new WorkflowStep<EntryOperationStep>()
                : new WorkflowStep<SignalStep>();
            step.Id = steps[name];
            step.Name = name;
            step.ExternalId = $"/machine/states/{name}";

            foreach (var (signal, target) in states[name].Transitions.OrderBy(edge => edge.Key, StringComparer.Ordinal))
            {
                // Only a constant value is captured. Authored text is never evaluated as code.
                step.Outcomes.Add(new ValueOutcome
                {
                    Value = (Expression<Func<object, object>>)(_ => signal),
                    Label = $"{step.ExternalId}/when/{signal}",
                    NextStep = steps[target]
                });
            }

            definition.Steps.Add(step);
        }

        var stepIds = steps.ToFrozenDictionary(pair => pair.Key,
            pair => pair.Value.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal);
        var evidence = new SimulationEvidence(digest, definition.Id,
            NativeDefinitionVersion.Format(definition.Version), compiler, adapter, engine, stepIds,
            releaseId, releaseVersion);
        return (definition, evidence);
    }

    private static string VersionOf(Type type) =>
        type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? type.Assembly.GetName().Version!.ToString();
}
