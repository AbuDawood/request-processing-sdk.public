using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Simulation;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Retains only this scenario's scripted producer replies across invocation scopes.</summary>
internal sealed class ScriptRecorder
{
    private readonly Dictionary<string, EntryReply> _replies = new(StringComparer.Ordinal);

    /// <summary>Counts original script calls, excluding receipt lookups.</summary>
    internal int Calls
    {
        get; private set;
    }

    /// <summary>Counts invocation scopes whose synthetic service was disposed.</summary>
    internal int Disposals
    {
        get; private set;
    }

    /// <summary>Looks up an existing scripted effect without issuing it again.</summary>
    /// <param name="operationId">Original logical request key.</param>
    /// <returns>The saved reply, or null before invocation.</returns>
    internal EntryReply? Find(string operationId) => _replies.GetValueOrDefault(operationId);

    /// <summary>Records an effect before its acknowledgement can be withheld.</summary>
    /// <param name="reply">Answer produced by this invocation.</param>
    internal void Capture(EntryReply reply)
    {
        _replies.Add(reply.OperationId, reply);
        Calls++;
    }

    /// <summary>Records the end of one scoped service lifetime.</summary>
    internal void Released() => Disposals++;
}

/// <summary>Implements the selected entry binding from synthetic data inside one private invocation scope.</summary>
/// <typeparam name="T">Local input type resolved by the trusted entry contract.</typeparam>
/// <param name="script">Exact script selected from the verified registrations.</param>
/// <param name="recorder">Scenario-local record of replies and disposals.</param>
internal sealed class ScriptedEntryService<T>(EntryScript script, ScriptRecorder recorder) : IDisposable
{
    /// <summary>Captures the next typed answer under the original operation identity.</summary>
    /// <param name="input">Validated, immutable input snapshot.</param>
    /// <param name="context">Read-only invocation metadata.</param>
    /// <returns>The correlated reply, or null when the first acknowledgement is deliberately dropped.</returns>
    internal EntryReply? Invoke(WorkflowPayload<T> input, IOperationContext context)
    {
        var position = recorder.Calls;
        var answer = script.Answers[position];
        var reply = new EntryReply(context.RunId, context.VisitId, context.OperationId, script.Producer,
            input.Digest, answer);
        recorder.Capture(reply);
        return position == 0 && script.LoseFirstAcknowledgement ? null : reply;
    }

    /// <summary>Confirms that the private scope released the synthetic implementation.</summary>
    public void Dispose() => recorder.Released();
}
