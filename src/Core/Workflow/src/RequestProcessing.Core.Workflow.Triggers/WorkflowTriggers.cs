using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Messaging;

/// <summary>Stages a Start or referral on the referring application's enlisted sender unit.</summary>
/// <typeparam name="T">Business value accepted by the installed Start reader.</typeparam>
public sealed class WorkflowTriggers<T>
{
    private readonly IEnlistedOutbox _outbox;
    private readonly string _unit;
    private readonly WorkflowDataContract<T> _start;

    /// <summary>Requires the exact owner unit and Start contract selected by trusted host composition.</summary>
    /// <param name="outbox">Sender enlisted in the owner's transaction.</param>
    /// <param name="unit">Independent approved sender identity.</param>
    /// <param name="start">Installed typed Start schema.</param>
    public WorkflowTriggers(IEnlistedOutbox outbox, string unit, WorkflowDataContract<T> start)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        _outbox = outbox;
        _unit = ReleaseScope.Coordinate(unit);
        _start = TriggerProtocol.Reader(start);
        CheckUnit();
    }

    private void CheckUnit()
    {
        if (_outbox.Unit != _unit)
        {
            throw new ReleaseFailure("invalid-transaction");
        }
    }

    /// <summary>Stages one explicit Start with its original key and required correlation.</summary>
    /// <param name="id">Stable logical message identity independent of transport delivery.</param>
    /// <param name="cause">Owner occurrence that prompted the message.</param>
    /// <param name="request">Subject, purpose, producer key, typed input and correlation.</param>
    /// <param name="cancellationToken">Cancels staging. The caller rolls back on failure.</param>
    /// <returns>Completion of staging only. The owner still controls commit.</returns>
    public Task StageStartAsync(Guid id, string cause, WorkflowStart<T> request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return StageAsync(TriggerProtocol.Start, id, cause, request.Correlation, request.Subject,
            request.Purpose, request.Key, request.Input, cancellationToken);
    }

    /// <summary>Stages a referral whose purpose is fixed by the receiving installation.</summary>
    /// <param name="id">Stable logical message identity.</param>
    /// <param name="cause">Owner occurrence that prompted the referral.</param>
    /// <param name="correlation">Original approved diagnostic correlation.</param>
    /// <param name="referralId">Opaque identifier mapped to the subject at the receiver.</param>
    /// <param name="key">Stable producer key for this business obligation.</param>
    /// <param name="input">Typed Start value accompanying the referral.</param>
    /// <param name="cancellationToken">Cancels staging. The caller rolls back on failure.</param>
    /// <returns>Completion of staging pending the owner's commit.</returns>
    public Task StageReferralAsync(Guid id, string cause, string correlation, string referralId, string key, T input,
        CancellationToken cancellationToken = default) =>
        StageAsync(TriggerProtocol.Referral, id, cause, correlation, referralId, null, key, input, cancellationToken);

    private Task StageAsync(string contract, Guid id, string cause, string? correlation, string subject,
        string? purpose, string key, T input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (correlation == null || !IngressMetadata.ValidId(correlation))
        {
            throw new ReleaseFailure("invalid-ingress");
        }
        var body = TriggerProtocol.Encode(contract, subject, purpose, key, _start.Capture(input).ToArray());
        CheckUnit();
        return _outbox.StageAsync(new DurableMessage(contract, id, correlation, cause, body), token);
    }
}
