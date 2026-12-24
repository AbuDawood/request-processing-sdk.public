namespace RequestProcessing.Core.Workflow.Simulation;

/// <summary>Owns a single live execution on the immutable plan selected at admission.</summary>
public interface IWorkflowSession : IAsyncDisposable
{
    /// <summary>Identifies the private execution across observations. Empty if no execution was created.</summary>
    string InstanceId
    {
        get;
    }

    /// <summary>Returns the latest immutable observation snapshot, including evidence of earlier visits.</summary>
    SimulationResult Current
    {
        get;
    }

    /// <summary>Offers one fact to an expected visit of the original execution.</summary>
    /// <param name="expectedVisitId">Opaque identity of the wait that the caller observed.</param>
    /// <param name="signal">Named editor fact. The provider decides which edge to follow.</param>
    /// <param name="cancellationToken">Before delivery, cancellation preserves the wait.
    /// Once delivery may have begun, cancellation stops the attempt to prevent an unsafe retry.</param>
    /// <returns>The observed outcome. A stale visit leaves the current wait unchanged.</returns>
    /// <exception cref="ObjectDisposedException">The owner already disposed the session.</exception>
    Task<SimulationResult> SignalAsync(
        string expectedVisitId,
        string signal,
        CancellationToken cancellationToken = default);
}
