using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Simulation;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Stores authoritative replies separately from the observer for one private run.</summary>
/// <param name="scenario">Initial owner revision and fault sequence.</param>
/// <param name="plan">Verified command slot and owner binding.</param>
internal sealed class OwnerLedger(TaskScenario scenario, TaskSimulationPlan plan)
{
    private readonly Dictionary<string, (DecisionReceipt Receipt, bool Hidden)> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TaskFact Header, string Operation, DecisionReceipt Receipt)> _notifications = new(StringComparer.Ordinal);

    /// <summary>Returns the authoritative revision even if acknowledgement was lost.</summary>
    internal long Revision { get; private set; } = scenario.OwnerRevision;

    /// <summary>Counts actual decision invocations.</summary>
    internal int Calls
    {
        get; private set;
    }

    /// <summary>Counts successful scripted decisions.</summary>
    internal int Effects
    {
        get; private set;
    }

    /// <summary>Performs a conditional effect and saves its original response atomically under the session gate.</summary>
    /// <param name="reservation">Verified request.</param>
    /// <param name="outcome">Approved action result.</param>
    /// <returns>Known decision or no acknowledgement.</returns>
    internal DecisionReceipt? Commit(DecisionReceipt reservation, string outcome)
    {
        var request = reservation.Attempt;
        if (_records.TryGetValue(request.Id, out var original))
        {
            return original.Receipt.Replay(request, reservation.Digest) == "conflict" ? null : original.Receipt;
        }
        var behavior = Calls < scenario.Decisions.Length ? scenario.Decisions[Calls] : new OwnerBehavior(Refuse: true);
        Calls++;
        var refused = behavior.Refuse || request.Owner != Revision || Revision == long.MaxValue;
        var receipt = refused ? reservation with
        {
            Status = "refused"
        } : reservation with
        {
            Status = "applied",
            Outcome = outcome
        };
        if (!refused)
        {
            var header = behavior.Notification ?? new TaskFact(
                ScriptedTaskAuthority.Hash("owner-notice", request.Run, request.Id), outcome,
                plan.Bindings.Links[plan.Command].Binding, request.Visit, request.Activation, Revision + 1, scenario.Subject);
            _notifications.Add(request.Id, (header, plan.Command, receipt));
            Revision++;
            Effects++;
        }
        _records.Add(request.Id, (receipt, behavior.HideReceipt));
        return behavior.LoseReply ? null : receipt;
    }

    /// <summary>Reads only recorded evidence without dispatching a new decision.</summary>
    /// <param name="id">Original attempt.</param>
    /// <returns>Original receipt when visible.</returns>
    internal DecisionReceipt? Find(string id) =>
        _records.TryGetValue(id, out var row) && !row.Hidden ? row.Receipt : null;

    /// <summary>Returns the original notification independently of receipt visibility.</summary>
    /// <param name="id">Original attempt.</param>
    /// <returns>Owner evidence emitted on commit, or null without an effect.</returns>
    internal (TaskFact Header, string Operation, DecisionReceipt Receipt)? Notification(string id) =>
        _notifications.TryGetValue(id, out var notice) ? notice : null;

    /// <summary>Advances the owner watermark for a verified cancellation.</summary>
    /// <param name="revision">Confirmed owner revision.</param>
    internal void Cancel(long revision) => Revision = revision;
}

/// <summary>Binds one scoped interactive adapter to the private ledger.</summary>
/// <param name="ledger">Host-owned receipts.</param>
/// <param name="authority">Typed evidence checks.</param>
internal sealed class ScriptedTaskOwner(OwnerLedger ledger, ScriptedTaskAuthority authority)
{
    /// <summary>Applies a validated interaction once.</summary>
    /// <param name="receipt">Conditional request.</param>
    /// <param name="slot">Interactive contract slot.</param>
    /// <param name="outcome">Expected success result.</param>
    /// <returns>Scripted acknowledgement when available.</returns>
    internal DecisionReceipt? Invoke(DecisionReceipt receipt, string slot, string outcome)
    {
        authority.CheckResult(slot, outcome, receipt.Attempt.Id);
        return ledger.Commit(receipt, outcome);
    }
}
