namespace RequestProcessing.Core.Workflow.Data;

/// <summary>Retains a validated value independently of its source object and encoded buffers.</summary>
/// <typeparam name="T">The application type returned by the pinned reader.</typeparam>
public sealed class WorkflowPayload<T>
{
    private readonly byte[] _bytes;

    /// <summary>Verifies a complete normalized value and fixes its identity.</summary>
    /// <param name="contract">The exact schema and typed reader.</param>
    /// <param name="values">Immutable scalar fields validated by that schema.</param>
    /// <param name="outcome">The named operation result, absent for all other roles.</param>
    internal WorkflowPayload(WorkflowDataContract<T> contract, IReadOnlyDictionary<string, object?> values,
        string? outcome)
    {
        if (contract.Role == WorkflowDataRole.OperationResult)
        {
            WorkflowDataContract.CheckName(outcome, "/outcome");
        }
        else if (outcome is not null)
        {
            throw new WorkflowDataException("unexpected-outcome", "/outcome");
        }

        Contract = contract;
        Values = values;
        Outcome = outcome;
        _bytes = WorkflowDataCodec.Encode(contract, values, outcome);
        Digest = WorkflowDataCodec.Hash(_bytes);
        contract.Read(values);
    }

    /// <summary>Identifies the frozen schema and the only binding used for typed reads.</summary>
    public WorkflowDataContract<T> Contract
    {
        get;
    }

    /// <summary>Names the selected outcome on result payloads only.</summary>
    public string? Outcome
    {
        get;
    }

    /// <summary>Gives the lowercase SHA-256 of the canonical envelope.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Supplies validated scalar fields to permitted copies.</summary>
    internal IReadOnlyDictionary<string, object?> Values
    {
        get;
    }

    /// <summary>Reads the captured fields through the original typed binding.</summary>
    /// <returns>A detached application value whose edits cannot affect the snapshot.</returns>
    public T Read() => Contract.Read(Values);

    /// <summary>Exports the portable workflow-data/1 envelope.</summary>
    /// <returns>A private copy of the canonical UTF-8 bytes for the caller.</returns>
    public byte[] ToArray() => (byte[])_bytes.Clone();
}
