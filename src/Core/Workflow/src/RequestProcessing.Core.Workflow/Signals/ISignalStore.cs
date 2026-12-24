using RequestProcessing.Core.Workflow.Dispatch;

namespace RequestProcessing.Core.Workflow.Signals;

/// <summary>Identifies an observed due head without granting any right to deliver or settle it.</summary>
/// <param name="RunId">Original admitted run.</param>
/// <param name="Ordinal">Oldest unsettled input.</param>
/// <param name="Epoch">Ownership generation observed at discovery.</param>
/// <param name="WakeUtc">Database wake time observed at discovery.</param>
public sealed record SignalCandidate(Guid RunId, long Ordinal, long Epoch, DateTimeOffset WakeUtc);

/// <summary>Owns scoped input order, one selected disposition and its database-clock claim across deliveries.</summary>
public interface ISignalStore
{
    /// <summary>Rechecks live permission and the protected wait, then records a terminal fact or an equivalent alias.</summary>
    /// <param name="input">Authenticated result and historical association.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>First immutable acceptance receipt, including on a retry.</returns>
    Task<SignalReceipt> ReceiveAsync(SignalInput input, CancellationToken cancellationToken);

    /// <summary>Discovers bounded pending work in the exact installed scope, placement and configuration.</summary>
    /// <param name="worker">Trusted worker binding.</param>
    /// <param name="limit">Maximum number of candidate runs.</param>
    /// <param name="cancellationToken">Cancels pending reads.</param>
    /// <returns>Head snapshots requiring an independent claim.</returns>
    Task<IReadOnlyList<SignalCandidate>> DueAsync(StartWorker worker, int limit, CancellationToken cancellationToken);

    /// <summary>Moves only the unchanged, unowned failed head behind eligible peers without settling any input.</summary>
    /// <param name="worker">Trusted worker binding.</param>
    /// <param name="candidate">Original discovery snapshot. New claims or dispositions invalidate it.</param>
    /// <param name="cancellationToken">Cancels the conditional update.</param>
    /// <returns>Completion of the guarded reschedule or a no-op on contention.</returns>
    Task DeferAsync(StartWorker worker, SignalCandidate candidate, CancellationToken cancellationToken);

    /// <summary>Fences the next eligible ordinal or recovers its existing reservation without overtaking earlier work.</summary>
    /// <param name="worker">Trusted worker binding.</param>
    /// <param name="runId">Exact admitted public run.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>A leased selection, or null when this poll requires no provider action.</returns>
    Task<SignalReservation?> ReserveAsync(StartWorker worker, Guid runId, CancellationToken cancellationToken);

    /// <summary>Rechecks eligibility and extends the original unexpired ownership before a wake.</summary>
    /// <param name="worker">Trusted worker binding.</param>
    /// <param name="reservation">Current claim and exact selected fact.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>The same reservation with its renewed database expiry.</returns>
    Task<SignalReservation> RenewAsync(StartWorker worker, SignalReservation reservation, CancellationToken cancellationToken);

    /// <summary>Commits one verified disposition and successor under the live database fence.</summary>
    /// <param name="worker">Trusted worker binding.</param>
    /// <param name="reservation">Still-current selection.</param>
    /// <param name="checkpoint">Verified provider evidence for this reservation.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>The applied disposition, independently of the immutable ingress receipt.</returns>
    Task<SignalReceipt> SettleAsync(StartWorker worker, SignalReservation reservation, SignalCheckpoint checkpoint,
        CancellationToken cancellationToken);

    /// <summary>Relinquishes live ownership while preserving the selected input for recovery.</summary>
    /// <param name="worker">Trusted worker binding.</param>
    /// <param name="reservation">Current claim to release.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Completion after the guarded release.</returns>
    Task ReleaseAsync(StartWorker worker, SignalReservation reservation, CancellationToken cancellationToken);
}
