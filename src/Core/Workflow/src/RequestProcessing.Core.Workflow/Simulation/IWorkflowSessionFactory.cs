using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Simulation;

/// <summary>Creates isolated provider sessions that can outlive a single signal script.</summary>
public interface IWorkflowSessionFactory
{
    /// <summary>Starts one execution of the selected release and observes its initial checkpoint.</summary>
    /// <param name="plan">Immutable plan pinned at admission.</param>
    /// <param name="cancellationToken">Requests cancellation of startup or observation.</param>
    /// <returns>A session owned by the caller. Inspect its current status before sending a signal.</returns>
    Task<IWorkflowSession> OpenAsync(WorkflowPlan plan, CancellationToken cancellationToken = default);
}
