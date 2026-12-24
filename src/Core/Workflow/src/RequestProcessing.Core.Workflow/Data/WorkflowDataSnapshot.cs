namespace RequestProcessing.Core.Workflow.Data;

/// <summary>Separates immutable input from the working values used to prepare a proposal.</summary>
/// <typeparam name="TInput">Application type of the declared input.</typeparam>
/// <typeparam name="TWorking">Application type of the provider's working snapshot.</typeparam>
public sealed class WorkflowDataSnapshot<TInput, TWorking>
{
    /// <summary>Pairs validated input and working data without assuming authority to advance.</summary>
    /// <param name="input">A start, signal or operation input.</param>
    /// <param name="working">Working values prior to the proposed change.</param>
    public WorkflowDataSnapshot(WorkflowPayload<TInput> input, WorkflowPayload<TWorking> working)
    {
        if (input.Contract.Role is not (WorkflowDataRole.Start or WorkflowDataRole.Signal or WorkflowDataRole.OperationInput)
            || working.Contract.Role != WorkflowDataRole.Working)
        {
            throw new WorkflowDataException("invalid-snapshot", "/role");
        }
        Input = input;
        Working = working;
    }

    /// <summary>Preserves the original input through every proposal.</summary>
    public WorkflowPayload<TInput> Input
    {
        get;
    }

    /// <summary>Contains the working values used for every copy in a single decision.</summary>
    public WorkflowPayload<TWorking> Working
    {
        get;
    }

    /// <summary>Prepares the permitted working changes as one detached candidate.</summary>
    /// <typeparam name="TResult">The typed evidence declared for this outcome.</typeparam>
    /// <param name="mapping">The original mapping pinned by the caller.</param>
    /// <param name="result">The named result eligible for evaluation.</param>
    /// <returns>A complete new candidate for provider validation and commitment.</returns>
    /// <exception cref="WorkflowDataException">A mismatch or invalid copy prevents the entire proposal.</exception>
    public WorkflowDataSnapshot<TInput, TWorking> Prepare<TResult>(WorkflowDataMapping mapping,
        OperationResult<TResult> result) => new(Input, mapping.Prepare(this, result, Working.Contract));

    /// <summary>Projects only declared output fields for a terminal decision.</summary>
    /// <typeparam name="TResult">The typed evidence for the terminal decision.</typeparam>
    /// <typeparam name="TOutput">The type visible through the output contract.</typeparam>
    /// <param name="mapping">A pinned mapping targeting terminal output.</param>
    /// <param name="result">Evidence for the named terminal outcome.</param>
    /// <param name="output">The original terminal output schema.</param>
    /// <returns>A proposed output. The provider must commit before authorized disclosure.</returns>
    public WorkflowPayload<TOutput> Project<TResult, TOutput>(WorkflowDataMapping mapping,
        OperationResult<TResult> result, WorkflowDataContract<TOutput> output)
    {
        if (output.Role != WorkflowDataRole.Output)
        {
            throw new WorkflowDataException("invalid-output", "/role");
        }
        return mapping.Prepare(this, result, output);
    }
}
