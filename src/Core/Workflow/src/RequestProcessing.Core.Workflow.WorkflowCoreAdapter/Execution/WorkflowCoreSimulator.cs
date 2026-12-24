using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Simulation;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Runs each live or scripted scenario on a separate in-memory Workflow Core host.</summary>
public sealed class WorkflowCoreSimulator : IWorkflowSimulator, IWorkflowSessionFactory
{
    private readonly TimeSpan _timeout;

    /// <summary>Configures the maximum time to observe each committed checkpoint.</summary>
    /// <param name="timeout">Defaults to five seconds. Zero allows no time for observation.</param>
    /// <exception cref="ArgumentOutOfRangeException">The deadline is negative or exceeds the timer range.</exception>
    public WorkflowCoreSimulator(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(5);
        ArgumentOutOfRangeException.ThrowIfLessThan(_timeout, TimeSpan.Zero, nameof(timeout));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_timeout, TimeSpan.FromMilliseconds(uint.MaxValue - 1), nameof(timeout));
    }

    /// <summary>Registers the exact translation and starts a single isolated execution.</summary>
    /// <param name="plan">Validated release selected for this execution.</param>
    /// <param name="cancellationToken">Requests cancellation of startup or initial observation.</param>
    /// <returns>A caller-owned session. Only a verified waiting status admits further signals.</returns>
    /// <exception cref="ArgumentNullException">The plan is null.</exception>
    public Task<IWorkflowSession> OpenAsync(WorkflowPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return WorkflowCoreSession.OpenAsync(plan, _timeout, cancellationToken);
    }

    /// <summary>Offers scripted inputs to one live session and closes it before returning.</summary>
    /// <param name="plan">Validated workflow to translate.</param>
    /// <param name="signals">Ordered editor inputs, without assertions or expected destinations.</param>
    /// <param name="cancellationToken">Requests cancellation of this scenario.</param>
    /// <returns>Recorded observations, definition identity and the reason execution stopped.</returns>
    /// <exception cref="ArgumentNullException">The plan or signal list is null.</exception>
    public async Task<SimulationResult> SimulateAsync(WorkflowPlan plan, IReadOnlyList<string> signals,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signals);
        await using var session = await OpenAsync(plan, cancellationToken);
        var result = session.Current;
        if (result.Status is not (SimulationStatus.Waiting or SimulationStatus.Completed))
        {
            return result;
        }

        foreach (var signal in signals)
        {
            result = await session.SignalAsync(result.Observations[^1].VisitId, signal, cancellationToken);
            if (result.Status is not (SimulationStatus.Waiting or SimulationStatus.Completed))
            {
                return result;
            }
        }

        return cancellationToken.IsCancellationRequested
            ? result with
            {
                Status = SimulationStatus.Cancelled,
                Message = "Simulation cancelled."
            }
            : result;
    }
}
