using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Binds the admitted input to exactly one occurrence.</summary>
/// <param name="VisitId">Native pointer.</param>
/// <param name="Input">Named edge.</param>
/// <param name="Evidence">Canonical evidence digest.</param>
internal sealed record TaskWake(string VisitId, string Input, string Evidence);

/// <summary>Resumes a private human wait only on the correlated typed wake.</summary>
internal sealed class HumanTaskStep : StepBody
{
    /// <summary>Separates this profile from editor signals and entry operations.</summary>
    internal const string EventName = "simulation.task";

    /// <summary>Suspends the pointer or returns the approved name for native outcome matching.</summary>
    /// <param name="context">Engine execution pointer.</param>
    /// <returns>Native wait, outcome or terminal instruction.</returns>
    public override ExecutionResult Run(IStepExecutionContext context)
    {
        if (context.Step.Outcomes.Count == 0)
        {
            return ExecutionResult.Next();
        }
        var pointer = context.ExecutionPointer;
        if (!pointer.EventPublished)
        {
            return ExecutionResult.WaitForEvent(EventName, SignalStep.Key(context.Workflow.Id, pointer.Id), DateTime.UnixEpoch);
        }
        if (pointer.EventData is not TaskWake wake || wake.VisitId != pointer.Id || wake.Evidence.Length != 64
            || !SignalStep.Accepts(context.Step, wake.Input))
        {
            throw new InvalidOperationException("Unexpected task evidence.");
        }
        return ExecutionResult.Outcome(wake.Input);
    }
}
