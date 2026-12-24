namespace RequestProcessing.Core.Workflow.Telemetry;

/// <summary>Reports authorized queue ages separately from read-model coverage and availability.</summary>
public sealed class WorkflowHealth
{
    private WorkflowHealth()
    {
    }

    /// <summary>Gets the count of ready obligations in this authorized slice.</summary>
    public long Backlog
    {
        get; private init;
    }

    /// <summary>Gets the age of the oldest recorded ready obligation, when known.</summary>
    public TimeSpan? ReadyAge
    {
        get; private init;
    }

    /// <summary>Gets the oldest observed wait age independently of projection lag.</summary>
    public TimeSpan? WaitAge
    {
        get; private init;
    }

    /// <summary>Gets the time between verified source and projection positions, if comparable.</summary>
    public TimeSpan? ProjectionLag
    {
        get; private init;
    }

    /// <summary>Indicates missing evidence in the authorized slice.</summary>
    public bool Partial
    {
        get; private init;
    }

    /// <summary>Indicates a projection behind its authorized freshness requirement.</summary>
    public bool Stale
    {
        get; private init;
    }

    /// <summary>Indicates whether the host could verify this source.</summary>
    public bool Available
    {
        get; private init;
    }

    /// <summary>Gets infrastructure health without inferring a workflow outcome.</summary>
    public string Status => !Available ? "unavailable" : Partial || Stale ? "degraded" : "healthy";

    /// <summary>Derives health from one already authorized observation.</summary>
    /// <param name="nowUtc">Observation time.</param>
    /// <param name="backlog">Ready work count for the visible slice.</param>
    /// <param name="oldestReadyUtc">Earliest readiness time.</param>
    /// <param name="oldestWaitUtc">Start time of the longest wait.</param>
    /// <param name="latestSourceUtc">Latest known source position time.</param>
    /// <param name="projectedThroughUtc">Last contiguously projected position time.</param>
    /// <param name="partial">Whether evidence is incomplete.</param>
    /// <param name="stale">Whether the snapshot is stale.</param>
    /// <param name="available">Whether this source is available.</param>
    /// <returns>Fresh health measurements without any read or mutation of workflow state.</returns>
    public static WorkflowHealth Observe(DateTimeOffset nowUtc, long backlog, DateTimeOffset? oldestReadyUtc,
        DateTimeOffset? oldestWaitUtc, DateTimeOffset? latestSourceUtc, DateTimeOffset? projectedThroughUtc,
        bool partial, bool stale, bool available)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(backlog);
        var result = new WorkflowHealth
        {
            Backlog = backlog,
            ReadyAge = Age(nowUtc, oldestReadyUtc),
            WaitAge = Age(nowUtc, oldestWaitUtc),
            ProjectionLag = Age(latestSourceUtc, projectedThroughUtc),
            Partial = partial,
            Stale = stale,
            Available = available
        };
        WorkflowTelemetry.Measure(result);
        return result;
    }

    private static TimeSpan? Age(DateTimeOffset? end, DateTimeOffset? start) =>
        end.HasValue && start.HasValue ? end > start ? end - start : TimeSpan.Zero : null;
}
