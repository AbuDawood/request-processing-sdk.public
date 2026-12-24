using System.Collections.ObjectModel;

namespace RequestProcessing.Core.Workflow.Decisions;

/// <summary>Describes whether one standalone signal selects a transition and why it might be refused.</summary>
public enum DecisionDisposition
{
    /// <summary>A required argument is absent or a name violates the workflow/1 grammar.</summary>
    InvalidInput,

    /// <summary>The supplied plan has no state with this well-formed name.</summary>
    UnknownState,

    /// <summary>The current state already ends the machine.</summary>
    Closed,

    /// <summary>The current wait has no matching edge. The signal is discarded.</summary>
    Unhandled,

    /// <summary>The signal selects exactly one edge, including a possible self-loop.</summary>
    Applied
}

/// <summary>Describes a standalone decision without creating a visit or committing a hosted transition.</summary>
public sealed record WorkflowDecision
{
    /// <summary>Captures one decision, omitting both state fields when evaluation was impossible.</summary>
    /// <param name="disposition">Classification of the transition or refusal.</param>
    /// <param name="reason">Stable code explaining the first applicable decision rule.</param>
    /// <param name="state">Resulting authored name when a state could be established.</param>
    /// <param name="isTerminal">Whether the resulting state ends the machine, if known.</param>
    internal WorkflowDecision(DecisionDisposition disposition, string reason, string? state = null, bool? isTerminal = null)
    {
        Disposition = disposition;
        Reason = reason;
        State = state;
        IsTerminal = isTerminal;
    }

    /// <summary>Only <see cref="DecisionDisposition.Applied"/> selects an edge, even when the name is unchanged.</summary>
    public DecisionDisposition Disposition
    {
        get;
    }

    /// <summary>
    /// Explains the decision without echoing rejected input. Codes in precedence order are missing-plan,
    /// invalid-state, invalid-signal, unknown-state, terminal-state, no-transition and matched-transition.
    /// </summary>
    public string Reason
    {
        get;
    }

    /// <summary>Gives the target on success, the same state for a closed or unhandled signal, otherwise null.</summary>
    public string? State
    {
        get;
    }

    /// <summary>Indicates whether the resulting state is terminal, or null when no state could be established.</summary>
    public bool? IsTerminal
    {
        get;
    }

    /// <summary>Lists newly requested operation slots in order. Service-free decisions issue no operations.</summary>
    public IReadOnlyList<string> Issued => ReadOnlyCollection<string>.Empty;
}
