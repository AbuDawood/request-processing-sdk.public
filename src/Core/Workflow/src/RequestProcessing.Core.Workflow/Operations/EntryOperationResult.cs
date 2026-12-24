using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Captures one immutable final answer while retaining its local type for the pinned reader.</summary>
public sealed class EntryOperationResult
{
    private readonly byte[] _bytes;
    private readonly Func<WorkflowDataContract, object> _decode;

    private EntryOperationResult(string outcome, string digest, byte[] bytes, Func<WorkflowDataContract, object> decode)
    {
        Outcome = outcome;
        Digest = digest;
        _bytes = bytes;
        _decode = decode;
    }

    /// <summary>Names the exact service outcome to pass to native outcome matching.</summary>
    public string Outcome
    {
        get;
    }

    /// <summary>Identifies the canonical result including its schema and outcome.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Captures an answer without exposing mutable application data.</summary>
    /// <typeparam name="T">Local type bound to this particular outcome.</typeparam>
    /// <param name="result">Named B2 result supplied by the script.</param>
    /// <returns>A frozen answer that can be checked against the original reader.</returns>
    public static EntryOperationResult From<T>(OperationResult<T> result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var bytes = result.Payload.ToArray();
        return new(result.Outcome, result.Payload.Digest, bytes, reader =>
        {
            if (reader is not WorkflowDataContract<T> typed)
            {
                throw new BindingFailure("result-type", "/outcome");
            }

            var decoded = WorkflowDataCodec.Decode(bytes, typed);
            if (!bytes.AsSpan().SequenceEqual(decoded.ToArray()))
            {
                throw new BindingFailure("noncanonical-result", "/outcome");
            }

            return decoded;
        });
    }

    /// <summary>Reads the named result using the requested typed schema.</summary>
    /// <typeparam name="T">Local result type.</typeparam>
    /// <param name="reader">Exact schema for this outcome.</param>
    /// <returns>A fresh typed result decoded from the captured bytes.</returns>
    public OperationResult<T> Read<T>(WorkflowDataContract<T> reader) =>
        new((WorkflowPayload<T>)_decode(reader ?? throw new WorkflowDataException("missing-reader", "/schemaId")));

    /// <summary>Checks the named result against the trusted reader and its canonical encoding.</summary>
    /// <param name="contract">The immutable entry requirement.</param>
    internal void Verify(ServiceContract contract)
    {
        if (!contract.Outcomes.TryGetValue(Outcome, out var reader))
        {
            throw new BindingFailure("unknown-outcome", "/outcome");
        }

        _decode(reader);
    }

    /// <summary>Compares complete canonical result envelopes.</summary>
    /// <param name="other">Candidate redelivery.</param>
    /// <returns>True when the original answer can be reused.</returns>
    internal bool Matches(EntryOperationResult other) => _bytes.AsSpan().SequenceEqual(other._bytes);
}

/// <summary>Correlates a synthetic producer's answer to the request and immutable input it received.</summary>
/// <param name="RunId">Originating simulation run.</param>
/// <param name="VisitId">Original request pointer.</param>
/// <param name="OperationId">Logical invocation key.</param>
/// <param name="Producer">Pinned service identity including its content digest.</param>
/// <param name="InputDigest">Digest of the exact operation input.</param>
/// <param name="Result">Named typed result returned by the producer.</param>
public sealed record EntryReply(Guid RunId, string VisitId, string OperationId, CapabilityRef Producer,
    string InputDigest, EntryOperationResult Result);
