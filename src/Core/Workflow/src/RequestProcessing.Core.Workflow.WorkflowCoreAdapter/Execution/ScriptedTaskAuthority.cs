using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Simulation;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Implements the fixture resolver and actor policy inside the verified host scope.</summary>
/// <param name="plan">Approved operations.</param>
/// <param name="scenario">Fixed synthetic inputs for this host.</param>
internal sealed class ScriptedTaskAuthority(TaskSimulationPlan plan, TaskScenario scenario)
{
    /// <summary>Derives a collision-resistant digest from an ordered tuple of evidence.</summary>
    /// <param name="fields">Stable scalar values and immutable records.</param>
    /// <returns>Lowercase SHA-256 over the encoded tuple.</returns>
    internal static string Hash(params object?[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));

    /// <summary>Captures a text input and verifies the exact pinned reader.</summary>
    /// <param name="slot">Operation link.</param>
    /// <param name="input">Synthetic value.</param>
    /// <returns>Digest of the typed canonical envelope.</returns>
    internal string Input(string slot, string input)
    {
        var reader = (WorkflowDataContract<string>)plan.Bindings.Required[slot].Input;
        var frozen = reader.Capture(input);
        if (WorkflowDataCodec.Decode(frozen.ToArray(), reader).Read() != input)
        {
            throw new BindingFailure("input-mismatch", "/task");
        }
        return frozen.Digest;
    }

    /// <summary>Creates the only admissible reply for the current resolver invocation.</summary>
    /// <param name="intent">Correlated assignment request.</param>
    /// <param name="index">Script position.</param>
    /// <returns>Original immutable answer or no answer for an unresolved query.</returns>
    internal AssignmentReply? Resolve(ResolutionIntent intent, int index)
    {
        if (index >= scenario.Answers.Length)
        {
            return null;
        }
        var answer = scenario.Answers[index];
        CheckResult(plan.Resolver, answer.Outcome, answer.Assignment.Target);
        return new AssignmentReply(intent, answer.Outcome, answer.Assignment);
    }

    /// <summary>Checks named result evidence against the installed output reader.</summary>
    /// <param name="slot">Pinned service.</param>
    /// <param name="outcome">Named result.</param>
    /// <param name="value">Synthetic response text.</param>
    /// <returns>Verified canonical result digest.</returns>
    internal string CheckResult(string slot, string outcome, string value)
    {
        if (plan.Bindings.Required[slot].Outcomes.GetValueOrDefault(outcome) is not WorkflowDataContract<string> reader)
        {
            throw new BindingFailure("invalid-result", "/task");
        }
        var result = new OperationResult<string>(outcome, reader, value).Payload;
        var actual = WorkflowDataCodec.Decode(result.ToArray(), reader);
        if (actual.Outcome != outcome || actual.Read() != value)
        {
            throw new BindingFailure("result-mismatch", "/task");
        }
        return result.Digest;
    }

    /// <summary>Evaluates a current actor against the actual target and enabled actions.</summary>
    /// <param name="actor">Trusted fixture handle.</param>
    /// <param name="target">Verified assignment.</param>
    /// <param name="grants">Current policy snapshot.</param>
    /// <returns>Authorized actions or an empty set on uncertainty.</returns>
    internal ImmutableArray<string> Actions(string actor, AssignmentEvidence? target, ImmutableArray<TaskGrant> grants)
    {
        if (target == null || actor == scenario.Subject || string.IsNullOrWhiteSpace(actor)
            || target.Kind == "User" && target.Target != actor || grants.IsDefaultOrEmpty)
        {
            return [];
        }
        var matches = grants.Where(x => x.Actor == actor && x.Target == target.Target).Take(2).ToArray();
        if (matches.Length != 1)
        {
            return [];
        }
        Input(plan.Authorization, actor);
        ImmutableArray<string> actions = !matches[0].Actions.IsDefault
            ? matches[0].Actions.Intersect(plan.Policy.Enabled, StringComparer.Ordinal).ToImmutableArray() : [];
        CheckResult(plan.Authorization, actions.IsEmpty ? "denied" : "allowed", actor);
        return actions;
    }
}
