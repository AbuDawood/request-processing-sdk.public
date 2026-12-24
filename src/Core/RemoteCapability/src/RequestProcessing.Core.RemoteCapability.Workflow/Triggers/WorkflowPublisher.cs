using System.Data;
using System.Data.Common;
using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Messaging;

namespace RequestProcessing.Core.RemoteCapability.Workflow;

/// <summary>Stages one installed Start or referral and its immutable original in the application's open transaction.</summary>
/// <typeparam name="T">Application value accepted by the approved Workflow Start reader.</typeparam>
/// <remarks>Use the host's approved transaction adapter and original store. The caller must roll back on any failure.</remarks>
public sealed class WorkflowPublisher<T> : IRemoteSender<T>
{
    private readonly RemoteTrust _business;
    private readonly RemoteGrant _grant;
    private readonly WorkflowDataContract<T> _start;
    private readonly string _unit;
    private readonly string _purpose;
    private readonly bool _referral;
    private readonly Func<DbTransaction, IEnlistedOutbox> _bind;
    private readonly Func<DbTransaction, DurableMessage, CancellationToken, Task> _retain;

    /// <summary>Installs a single application, service, operation and transaction unit at host composition.</summary>
    /// <param name="business">Business-side enrollment for this server and environment.</param>
    /// <param name="grant">Exact approved service trigger and version with publish authority.</param>
    /// <param name="start">Pinned Start schema and canonical encoder for the trigger.</param>
    /// <param name="unit">Expected logical unit of the application's sender.</param>
    /// <param name="purpose">Installed business purpose, sent only on explicit Start.</param>
    /// <param name="referral">True when the receiving registration supplies the purpose.</param>
    /// <param name="bind">Trusted adapter rejecting foreign or inactive transactions before returning the enlisted sender.</param>
    /// <param name="retain">Store the original by producer, application, service, operation, version and message ID in the same transaction.</param>
    public WorkflowPublisher(RemoteTrust business, RemoteGrant grant, WorkflowDataContract<T> start, string unit, string purpose,
        bool referral, Func<DbTransaction, IEnlistedOutbox> bind, Func<DbTransaction, DurableMessage, CancellationToken, Task> retain)
    {
        if (business?.Side != RemoteSide.Business || grant is not { ServiceId.Length: > 0, Direction: RemoteDirection.ToWorkflow, Scope: "publish" }
            || start?.Role != WorkflowDataRole.Start)
        {
            throw new ArgumentException("Expected an installed business trigger and Start contract.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(unit);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        _business = business;
        _grant = grant;
        _start = start;
        _unit = unit;
        _purpose = purpose;
        _referral = referral;
        _bind = bind ?? throw new ArgumentNullException(nameof(bind));
        _retain = retain ?? throw new ArgumentNullException(nameof(retain));
    }

    /// <summary>Rechecks authority and stages both records without committing, rolling back or starting the relay.</summary>
    /// <param name="input">Typed application value for this Start.</param>
    /// <param name="publication">Original business key, logical message identity and causal metadata.</param>
    /// <param name="transaction">Active application transaction on the registered sender connection.</param>
    /// <param name="cancellationToken">Cancels staging while the caller retains ownership of the transaction.</param>
    /// <returns>Completion of tentative staging only. The caller still controls the outcome.</returns>
    public Task StageAsync(T input, RemotePublication publication, DbTransaction transaction, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(publication);
        ArgumentNullException.ThrowIfNull(transaction);
        _business.Demand(_grant);
        if (transaction.Connection?.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("Expected an active sender transaction.");
        }
        var outbox = new RetainingOutbox(_bind(transaction), transaction, this);
        var triggers = new WorkflowTriggers<T>(outbox, _unit, _start);
        return _referral
            ? triggers.StageReferralAsync(publication.Id, publication.Cause, publication.Correlation, publication.Subject,
                publication.BusinessKey, input, cancellationToken)
            : triggers.StageStartAsync(publication.Id, publication.Cause,
                new WorkflowStart<T>(publication.Subject, _purpose, publication.BusinessKey, input, publication.Correlation),
                cancellationToken);
    }

    private sealed class RetainingOutbox(IEnlistedOutbox sender, DbTransaction transaction, WorkflowPublisher<T> owner)
        : IEnlistedOutbox
    {
        /// <inheritdoc/>
        public string Unit => sender.Unit;

        /// <summary>Retains the same encoded message supplied to the enlisted outbox.</summary>
        /// <param name="message">Detached Workflow frame.</param>
        /// <param name="cancellationToken">Caller deadline for both writes.</param>
        /// <returns>Completion of both writes within the caller's transaction.</returns>
        public async Task StageAsync(DurableMessage message, CancellationToken cancellationToken = default)
        {
            await owner._retain(transaction, message, cancellationToken);
            owner._business.Demand(owner._grant);
            await sender.StageAsync(message, cancellationToken);
        }
    }
}
