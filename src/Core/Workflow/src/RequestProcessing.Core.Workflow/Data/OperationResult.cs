namespace RequestProcessing.Core.Workflow.Data;

/// <summary>Pairs a named result with the exact typed evidence an operation returned.</summary>
/// <typeparam name="T">The .NET representation of this outcome's evidence.</typeparam>
public sealed class OperationResult<T>
{
    /// <summary>Captures fresh result evidence through a declared result schema.</summary>
    /// <param name="outcome">Name to match against a pinned outcome mapping.</param>
    /// <param name="contract">The result shape for this outcome.</param>
    /// <param name="value">The application's returned evidence.</param>
    public OperationResult(string outcome, WorkflowDataContract<T> contract, T value)
        : this(contract.Capture(value, outcome))
    {
    }

    /// <summary>Restores a named result without applying current defaults.</summary>
    /// <param name="payload">An envelope already validated with its original result reader.</param>
    public OperationResult(WorkflowPayload<T> payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        Outcome = payload.Outcome ?? throw new WorkflowDataException("missing-outcome", "/outcome");
        Payload = payload;
    }

    /// <summary>Gives the exact name used to select permitted field copies.</summary>
    public string Outcome
    {
        get;
    }

    /// <summary>Retains the validated evidence with the outcome covered by its digest.</summary>
    public WorkflowPayload<T> Payload
    {
        get;
    }
}
