using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Simulation;

/// <summary>Executes an isolated scenario and reports observations from the selected provider.</summary>
public interface IWorkflowSimulator
{
    /// <summary>Starts the exact compiled plan and admits editor signals in the supplied order.</summary>
    /// <param name="plan">Validated, immutable definition for this run.</param>
    /// <param name="signals">Facts to offer after the initial wait. Expected states are never inputs.</param>
    /// <param name="cancellationToken">Requests cancellation of execution and observation.</param>
    /// <returns>A task yielding the recorded visits, stopping condition and execution evidence.</returns>
    Task<SimulationResult> SimulateAsync(
        WorkflowPlan plan,
        IReadOnlyList<string> signals,
        CancellationToken cancellationToken = default);
}
