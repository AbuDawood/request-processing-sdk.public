namespace RequestProcessing.Core.Workflow.Data;

/// <summary>Restricts field reads to immutable facts available for this decision.</summary>
public enum WorkflowDataSource
{
    /// <summary>The original start, signal or operation arguments.</summary>
    Input,
    /// <summary>The working state before any proposed copies.</summary>
    Working,
    /// <summary>The payload of the selected outcome.</summary>
    Result
}

/// <summary>Copies one declared scalar without evaluating expressions.</summary>
/// <param name="Source">The original record supplying the value.</param>
/// <param name="Field">Declared field in the source record.</param>
/// <param name="Destination">Unique working or output field to receive the value.</param>
public sealed record WorkflowFieldCopy(WorkflowDataSource Source, string Field, string Destination);

/// <summary>Freezes one outcome's permitted copies and the exact schemas at both ends.</summary>
public sealed class WorkflowDataMapping
{
    private readonly WorkflowDataContract _input;
    private readonly WorkflowDataContract _working;
    private readonly WorkflowDataContract _result;
    private readonly WorkflowDataContract _target;
    private readonly WorkflowFieldCopy[] _copies;

    /// <summary>Validates a mapping before it can be applied to any snapshot.</summary>
    /// <param name="id">Case-sensitive mapping family.</param>
    /// <param name="version">Exact revision of these copies.</param>
    /// <param name="outcome">Only this named result can supply data.</param>
    /// <param name="input">Schema of the immutable input.</param>
    /// <param name="working">Schema of the prior working values.</param>
    /// <param name="result">Declared evidence shape for this outcome.</param>
    /// <param name="target">The same working schema or a separate terminal output schema.</param>
    /// <param name="copies">Up to 64 permitted copies with distinct destinations.</param>
    public WorkflowDataMapping(string id, int version, string outcome, WorkflowDataContract input,
        WorkflowDataContract working, WorkflowDataContract result, WorkflowDataContract target,
        IEnumerable<WorkflowFieldCopy> copies)
    {
        WorkflowDataContract.CheckName(id, "/mapping");
        WorkflowDataContract.CheckName(outcome, "/outcome");
        if (version is < 1 or > 999999999
            || input.Role is not (WorkflowDataRole.Start or WorkflowDataRole.Signal or WorkflowDataRole.OperationInput)
            || working.Role != WorkflowDataRole.Working || result.Role != WorkflowDataRole.OperationResult
            || (target.Role != WorkflowDataRole.Output && !Matches(working, target)))
        {
            throw new WorkflowDataException("invalid-mapping", "/mapping");
        }

        Id = id;
        Version = version;
        Outcome = outcome;
        _input = input;
        _working = working;
        _result = result;
        _target = target;

        var limited = copies.Take(65).ToArray();
        if (limited.Length > 64 || limited.Any(copy => copy is null))
        {
            throw new WorkflowDataException("invalid-copies", "/copies");
        }

        _copies = limited.OrderBy(copy => copy.Destination, StringComparer.Ordinal).ToArray();
        Digest = ValidateCopies();
    }

    /// <summary>Identifies a family of permitted copies.</summary>
    public string Id
    {
        get;
    }

    /// <summary>Identifies this mapping revision independently of schema versions.</summary>
    public int Version
    {
        get;
    }

    /// <summary>Names the result authorized by this mapping.</summary>
    public string Outcome
    {
        get;
    }

    /// <summary>Hashes the outcome, exact schema identities and destination-ordered copies.</summary>
    public string Digest
    {
        get;
    }

    private string ValidateCopies()
    {
        var descriptor = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var copy in _copies)
        {
            var source = copy.Source switch
            {
                WorkflowDataSource.Input => _input,
                WorkflowDataSource.Working => _working,
                WorkflowDataSource.Result => _result,
                _ => throw new WorkflowDataException("invalid-source", "/copies")
            };
            if (copy.Field is null || !source.Fields.TryGetValue(copy.Field, out var from)
                || copy.Destination is null || !_target.Fields.TryGetValue(copy.Destination, out var to))
            {
                throw new WorkflowDataException("undeclared-copy", "/copies");
            }
            if (from.Type != to.Type || (from.Nullable && !to.Nullable))
            {
                throw new WorkflowDataException("incompatible-copy", "/copies/" + to.Name);
            }
            if (!descriptor.TryAdd(to.Name, new Dictionary<string, object?>
            {
                ["source"] = copy.Source.ToString(),
                ["field"] = from.Name
            }))
            {
                throw new WorkflowDataException("duplicate-target", "/copies/" + to.Name);
            }
        }

        return WorkflowDataCodec.DescriptorDigest(new Dictionary<string, object?>
        {
            ["id"] = Id,
            ["version"] = Version,
            ["outcome"] = Outcome,
            ["input"] = _input.Digest,
            ["working"] = _working.Digest,
            ["result"] = _result.Digest,
            ["target"] = _target.Digest,
            ["copies"] = descriptor
        });
    }

    private static bool Matches(WorkflowDataContract expected, WorkflowDataContract actual) =>
        expected.GetType() == actual.GetType() && expected.Digest == actual.Digest;

    /// <summary>Prepares a complete candidate without modifying the provider's snapshot.</summary>
    /// <typeparam name="TInput">The pinned input type.</typeparam>
    /// <typeparam name="TWorking">The original working type.</typeparam>
    /// <typeparam name="TResult">The supplied evidence type.</typeparam>
    /// <typeparam name="TTarget">The intended working or terminal type.</typeparam>
    /// <param name="snapshot">Values before the transition.</param>
    /// <param name="result">Named result associated with this decision.</param>
    /// <param name="target">The exact schema the caller expects to receive.</param>
    /// <returns>An entirely validated proposal, with no commitment or external effects.</returns>
    internal WorkflowPayload<TTarget> Prepare<TInput, TWorking, TResult, TTarget>(
        WorkflowDataSnapshot<TInput, TWorking> snapshot, OperationResult<TResult> result,
        WorkflowDataContract<TTarget> target)
    {
        if (result.Outcome != Outcome || !Matches(_result, result.Payload.Contract)
            || !Matches(_input, snapshot.Input.Contract) || !Matches(_working, snapshot.Working.Contract)
            || !Matches(_target, target))
        {
            throw new WorkflowDataException("mapping-mismatch", "/mapping");
        }

        var candidate = target.Role == WorkflowDataRole.Working
            ? new Dictionary<string, object?>(snapshot.Working.Values, StringComparer.Ordinal)
            : new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var copy in _copies)
        {
            var source = copy.Source switch
            {
                WorkflowDataSource.Input => snapshot.Input.Values,
                WorkflowDataSource.Working => snapshot.Working.Values,
                WorkflowDataSource.Result => result.Payload.Values,
                _ => throw new InvalidOperationException("Invalid source in validated mapping.")
            };
            if (!source.TryGetValue(copy.Field, out var value))
            {
                throw new WorkflowDataException("missing-source", "/copies/" + copy.Destination);
            }
            candidate[copy.Destination] = value;
        }

        var fields = target.Validate(candidate, initialize: target.Role == WorkflowDataRole.Output);
        return new WorkflowPayload<TTarget>(target, fields, null);
    }
}
