using System.Diagnostics.CodeAnalysis;
using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Decisions;

/// <summary>Evaluates individual signals for standalone callers of the service-free workflow/1 profile.</summary>
public static class WorkflowMachine
{
    /// <summary>
    /// Decides at most one edge using only the supplied facts. Checks arguments in parameter order before
    /// looking up a state. Names match exactly. No signal is retained and only a provider can advance a hosted run.
    /// </summary>
    /// <param name="plan">The immutable release selected by the caller, independent of later activations.</param>
    /// <param name="currentState">Recorded state name. Use the plan's start name for an initial decision.</param>
    /// <param name="signal">One recorded signal name whose origin and freshness the caller has verified.</param>
    /// <returns>An immutable decision. Invalid arguments and unknown states yield a refusal without a state.</returns>
    public static WorkflowDecision Decide(WorkflowPlan? plan, string? currentState, string? signal)
    {
        if (plan is null)
        {
            return new(DecisionDisposition.InvalidInput, "missing-plan");
        }

        if (!IsName(currentState))
        {
            return new(DecisionDisposition.InvalidInput, "invalid-state");
        }

        if (!IsName(signal))
        {
            return new(DecisionDisposition.InvalidInput, "invalid-signal");
        }

        if (!plan.States.TryGetValue(currentState, out var state))
        {
            return new(DecisionDisposition.UnknownState, "unknown-state");
        }

        if (state.IsTerminal)
        {
            return new(DecisionDisposition.Closed, "terminal-state", currentState, true);
        }

        if (!state.Transitions.TryGetValue(signal, out var target))
        {
            return new(DecisionDisposition.Unhandled, "no-transition", currentState, false);
        }

        return new(DecisionDisposition.Applied, "matched-transition", target, plan.States[target].IsTerminal);
    }

    private static bool IsName([NotNullWhen(true)] string? name) =>
        name is { Length: > 0 and <= 80 } && char.IsAsciiLetter(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
