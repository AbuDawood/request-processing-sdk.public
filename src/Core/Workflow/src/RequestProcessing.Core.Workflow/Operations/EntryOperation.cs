using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;

namespace RequestProcessing.Core.Workflow.Operations;

/// <summary>Records a typed answer applied to a completed pointer with a verified, linked successor.</summary>
/// <param name="Reply">Original correlated final answer.</param>
/// <param name="Successor">Execution pointer created by the native engine.</param>
public sealed record EntryReceipt(EntryReply Reply, string Successor);

/// <summary>Protects the single invocation, staged answer and confirmed application of one simulated request.</summary>
/// <typeparam name="T">Local type of the declared operation input.</typeparam>
public sealed class EntryOperation<T>
{
    private readonly Lock _gate = new();
    private bool _reserved;
    private EntryReply? _answer;
    private EntryReceipt? _receipt;

    /// <summary>Freezes the intent for a verified native wait without invoking the service.</summary>
    /// <param name="plan">Reviewed binding, contract and dependency pins.</param>
    /// <param name="runId">Host-generated run identity.</param>
    /// <param name="visitId">Execution pointer from the observed subscription.</param>
    /// <param name="input">Captured operation input to verify against the host reader.</param>
    public EntryOperation(EntrySimulationPlan plan, Guid runId, string visitId, WorkflowPayload<T> input)
    {
        Plan = plan;
        Context = new EntryOperationContext(plan, runId, visitId);
        Input = VerifyInput(plan, input);
    }

    /// <summary>Identifies the immutable release, contract and manifest for the operation.</summary>
    public EntrySimulationPlan Plan
    {
        get;
    }

    /// <summary>Exposes the stable service invocation identity.</summary>
    public EntryOperationContext Context
    {
        get;
    }

    /// <summary>Holds the canonical input decoded by the trusted reader.</summary>
    public WorkflowPayload<T> Input
    {
        get;
    }

    /// <summary>Checks the local input type and canonical B2 envelope before starting or issuing a request.</summary>
    /// <param name="plan">Prepared entry requirement.</param>
    /// <param name="input">The scenario's captured value.</param>
    /// <returns>A detached input read under the exact entry schema.</returns>
    public static WorkflowPayload<T> VerifyInput(EntrySimulationPlan plan, WorkflowPayload<T> input)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(input);
        if (plan.Contract.Input is not WorkflowDataContract<T> reader)
        {
            throw new BindingFailure("input-type", "/input");
        }

        return WorkflowDataCodec.Decode(input.ToArray(), reader);
    }

    /// <summary>Claims the single invocation for this intent, including across competing callers.</summary>
    /// <returns>True only for the first reservation.</returns>
    public bool TryReserve()
    {
        lock (_gate)
        {
            if (_reserved)
            {
                return false;
            }

            _reserved = true;
            return true;
        }
    }

    /// <summary>Validates a producer answer or redelivery without reporting native progress.</summary>
    /// <param name="reply">Answer to compare with the frozen intent and any existing candidate.</param>
    /// <returns>The original staged answer. Contradictions fail without replacing it.</returns>
    public EntryReply Stage(EntryReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        if (reply.RunId != Context.RunId || reply.VisitId != Context.VisitId
            || reply.OperationId != Context.OperationId || reply.Producer != Plan.Producer
            || reply.InputDigest != Input.Digest || reply.Result is null)
        {
            throw new BindingFailure("reply-mismatch", "/reply");
        }

        reply.Result.Verify(Plan.Contract);
        lock (_gate)
        {
            if (!_reserved)
            {
                throw new BindingFailure("unissued-operation", "/reply");
            }
            if (_answer is not null && !_answer.Result.Matches(reply.Result))
            {
                throw new BindingFailure("result-conflict", "/reply");
            }

            return _answer ??= reply;
        }
    }

    /// <summary>Confirms application only after the adapter verifies completion and a unique successor.</summary>
    /// <param name="visitId">Completed source pointer observed in the native store.</param>
    /// <param name="outcome">Outcome actually recorded by the source.</param>
    /// <param name="successor">Pointer linked to that source in the same instance.</param>
    /// <returns>The original receipt for matching evidence. A conflicting checkpoint is refused.</returns>
    public EntryReceipt Confirm(string visitId, string outcome, string successor)
    {
        lock (_gate)
        {
            if (_answer is null || visitId != Context.VisitId || outcome != _answer.Result.Outcome
                || string.IsNullOrWhiteSpace(successor) || successor == visitId
                || (_receipt is not null && _receipt.Successor != successor))
            {
                throw new BindingFailure("checkpoint-mismatch", "/checkpoint");
            }

            return _receipt ??= new EntryReceipt(_answer, successor);
        }
    }
}
