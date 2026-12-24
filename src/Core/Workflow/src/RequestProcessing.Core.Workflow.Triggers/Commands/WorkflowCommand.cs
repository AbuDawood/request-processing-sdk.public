using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Messaging;

/// <summary>Maps a single authorized operation to its original command and independently authenticated result.</summary>
/// <typeparam name="TInput">Argument type installed for the command.</typeparam>
/// <typeparam name="TResult">Evidence type of the reserved outcome.</typeparam>
public sealed partial class WorkflowCommand<TInput, TResult>
{
    private readonly EntryBindingDescriptor _binding;
    private readonly LocalEntryIntent _intent;
    private readonly Guid _attempt;
    private readonly Guid _start;
    private readonly CapabilityRef _dispatch;
    private readonly CapabilityRef _replies;
    private readonly WorkflowPayload<TInput> _argument;
    private readonly WorkflowDataContract<TResult> _reader;
    private readonly string _association;
    private readonly DurableMessage _command;

    /// <summary>Exposes the original protected operation and wait for historical reply authorization.</summary>
    public LocalEntryIntent Intent => _intent;

    /// <summary>Checks a trusted command installation against its protected historical intent before use.</summary>
    /// <param name="binding">Installed command, result event and independent receipt lookup.</param>
    /// <param name="intent">Original trusted wait and immutable operation argument.</param>
    /// <param name="requestState">State declaring the request at the historical visit.</param>
    /// <param name="attemptId">Original sender authorization, shared by all redeliveries.</param>
    /// <param name="startOccurrence">Start occurrence that caused this command.</param>
    /// <param name="dispatchUnit">Independently installed Workflow dispatch pin.</param>
    /// <param name="resultUnit">Independent effect owner's result outbox pin.</param>
    public WorkflowCommand(EntryBindingDescriptor binding, LocalEntryIntent intent, string requestState,
        Guid attemptId, Guid startOccurrence, CapabilityRef dispatchUnit, CapabilityRef resultUnit)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(intent);
        var delivery = binding.Delivery;
        var evidence = binding.Evidence;
        if (!binding.HasSenderUnit || delivery.Kind != "command" || dispatchUnit?.Id != "workflow.dispatch" ||
            delivery.Transactions is not [{ Mode: "outbox", Unit: var installed }] || installed != dispatchUnit ||
            resultUnit == null || resultUnit.Id == dispatchUnit.Id)
        {
            throw new ReleaseFailure("invalid-transaction");
        }
        if (evidence.ResultEvent is not { } result || evidence.ReceiptQuery is not { } query ||
            query.Id == result.Id || query.Id == delivery.Connector.Id || result.Id == delivery.Connector.Id ||
            binding.Contract.Input is not WorkflowDataContract<TInput> input || binding.Contract.Outcomes.Count != 1 ||
            binding.Contract.Outcomes.GetValueOrDefault(intent.Wait.Signal) is not WorkflowDataContract<TResult> reader)
        {
            throw CommandProtocol.Conflict();
        }

        var wait = intent.Wait;
        var target = wait.Target;
        if (target.Contract != binding.Contract.Reference || wait.Owner != evidence.Authority.Id ||
            wait.Producer != evidence.Producer.Id || target.OwnerRevision != evidence.Authority.Version ||
            wait.ResultSchema != new CapabilityRef(reader.Id, reader.Version, reader.Digest) ||
            target.Operation != LocalEntryIntent.OperationId(wait.Scope, intent.RunId, target.Visit,
                CapabilityRef.Name(requestState), binding) ||
            target.Key != LocalEntryIntent.OwnerKey(target.Operation, binding) ||
            !Guid.TryParseExact(wait.Cause, "N", out var commandId) || wait.Cause != commandId.ToString("N") ||
            commandId == Guid.Empty || attemptId == Guid.Empty || startOccurrence == Guid.Empty ||
            commandId == attemptId || commandId == startOccurrence || attemptId == startOccurrence)
        {
            throw CommandProtocol.Conflict();
        }
        _binding = binding;
        _intent = intent;
        _attempt = attemptId;
        _start = startOccurrence;
        _dispatch = dispatchUnit;
        _replies = resultUnit;
        _reader = reader;
        _argument = intent.ReadInput(input);
        _association = CommandProtocol.Association(binding.Reference, intent, requestState, attemptId,
            startOccurrence, dispatchUnit, resultUnit);
        _command = CommandProtocol.Encode(delivery.Connector, commandId, startOccurrence, _association,
            intent, _argument.ToArray());
    }

    /// <summary>Stages the original command inside the authorized dispatch transaction without committing it.</summary>
    /// <param name="outbox">Enlisted Workflow sender. The owner rolls back on failure.</param>
    /// <param name="ct">Cancels staging.</param>
    /// <returns>Completion after the durable obligation has been staged.</returns>
    public Task StageCommandAsync(IEnlistedOutbox outbox, CancellationToken ct = default) =>
        CommandProtocol.StageAsync(outbox, _dispatch, _command, ct);

    /// <summary>Requires an independently authenticated original sender and an unchanged command before any effect.</summary>
    /// <param name="message">Received application envelope.</param>
    /// <param name="authenticatedUnit">Full unit pin supplied by the trusted listener.</param>
    /// <returns>The installed reader's original, detached operation argument.</returns>
    public WorkflowPayload<TInput> ReadCommand(DurableMessage message, CapabilityRef authenticatedUnit)
    {
        if (authenticatedUnit != _dispatch)
        {
            throw new ReleaseFailure("admission-forbidden");
        }
        CommandProtocol.Match(message, _command);
        return _argument;
    }
}
