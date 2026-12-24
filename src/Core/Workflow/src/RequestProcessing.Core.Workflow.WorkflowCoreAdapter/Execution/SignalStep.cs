using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Suspends one native visit or returns its published signal for native outcome matching.</summary>
internal sealed class SignalStep : StepBody
{
    private readonly Func<IStepExecutionContext, bool>? _permitted;

    /// <summary>Accepts the original plain editor signal profile.</summary>
    public SignalStep()
    {
    }

    /// <summary>Requires the exact framed input selected for an isolated durable visit.</summary>
    /// <param name="permitted">Check against the privately pinned reservation and source occurrence.</param>
    internal SignalStep(Func<IStepExecutionContext, bool> permitted) => _permitted = permitted;

    /// <summary>Names the only event admitted by this service-free simulation profile.</summary>
    internal const string EventName = "editor.signal";

    /// <summary>Addresses a single wait, including when the same state is entered again.</summary>
    /// <param name="instanceId">Private workflow instance identity.</param>
    /// <param name="visitId">Execution pointer allocated by the engine for this occurrence.</param>
    /// <returns>The correlation key for this wait alone.</returns>
    internal static string Key(string instanceId, string visitId) => $"{instanceId}/{visitId}";

    /// <summary>Checks signal membership without selecting a destination.</summary>
    /// <param name="step">Registered step associated with the observed wait.</param>
    /// <param name="signal">Editor signal offered to the current visit.</param>
    /// <returns>True if the step declares this exact signal.</returns>
    internal static bool Accepts(WorkflowStep step, string signal)
    {
        var source = $"{step.ExternalId}/when/{signal}";
        return step.Outcomes.Any(outcome => outcome.Label == source);
    }

    /// <summary>Decodes the authored signal in a retained plain or digest-bound event.</summary>
    /// <param name="data">Native event data from the pointer.</param>
    /// <returns>The signal name, or null for malformed input.</returns>
    internal static string? Decode(object? data) => (data as string)?.Split('/') switch
    {
        [var signal] => signal,
        ["signal-1", { Length: 64 } digest, var signal] when digest.All(char.IsAsciiHexDigitLower) => signal,
        _ => null
    };

    /// <summary>Completes a terminal step, waits on a new visit or returns a resumed visit's outcome.</summary>
    /// <param name="context">Current engine step and execution pointer.</param>
    /// <returns>The native instruction to continue, subscribe or follow the matching outcome.</returns>
    public override ExecutionResult Run(IStepExecutionContext context)
    {
        if (context.Step.Outcomes.Count == 0)
        {
            return ExecutionResult.Next();
        }

        var pointer = context.ExecutionPointer;
        if (!pointer.EventPublished)
        {
            return ExecutionResult.WaitForEvent(EventName, Key(context.Workflow.Id, pointer.Id), DateTime.UnixEpoch);
        }

        if (Decode(pointer.EventData) is not { } signal || !Accepts(context.Step, signal) ||
            !(_permitted?.Invoke(context) ?? Equals(pointer.EventData, signal)))
        {
            throw new InvalidOperationException("The published input is not valid for the active wait.");
        }

        return ExecutionResult.Outcome(signal);
    }
}
