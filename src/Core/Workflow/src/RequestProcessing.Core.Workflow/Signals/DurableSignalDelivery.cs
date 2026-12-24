using System.Runtime.ExceptionServices;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Telemetry;

namespace RequestProcessing.Core.Workflow.Signals;

/// <summary>Recovers one reserved result through its original provider and a fenced checkpoint handoff.</summary>
/// <param name="worker">Installed scope, placement, activation and lease policy for these deliveries.</param>
/// <param name="store">Trusted run directory and ordered reservations.</param>
/// <param name="reader">Exact historical reader in the same catalog.</param>
/// <param name="provider">Adapter verifying live waits and committed selections.</param>
/// <param name="observe">Optional sink for scoped diagnostics.</param>
public sealed class DurableSignalDelivery(StartWorker worker, ISignalStore store, IReleaseReader reader,
    ISignalProvider provider, Action<SignalObservation>? observe = null)
{
    private readonly LocalEntryProfile? _entry;

    /// <summary>Uses an independently installed local entry profile when the admitted release requires one.</summary>
    /// <param name="worker">Installed deployment and placement.</param>
    /// <param name="store">Durable evidence for this worker.</param>
    /// <param name="reader">Pinned historical catalog.</param>
    /// <param name="provider">Supervised provider adapter.</param>
    /// <param name="observe">Optional redacted observations.</param>
    /// <param name="localEntry">Verified installation, absent for ordinary deliveries.</param>
    public DurableSignalDelivery(StartWorker worker, ISignalStore store, IReleaseReader reader, ISignalProvider provider,
        Action<SignalObservation>? observe, LocalEntryProfile? localEntry)
        : this(worker, store, reader, provider, observe) => _entry = localEntry;

    /// <summary>Inspects a bounded set of due runs once each, leaving competing claims to their current owners.</summary>
    /// <param name="limit">Number of runs to inspect, from one through one hundred.</param>
    /// <param name="cancellationToken">Cancels discovery and subsequent attempts.</param>
    /// <returns>Count of verified application receipts settled by this pass.</returns>
    /// <remarks>After repairing eligible neighbors, rethrows the first run-specific failure. Shared failures stop immediately.</remarks>
    public async Task<int> RepairAsync(int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        cancellationToken.ThrowIfCancellationRequested();
        PlacementBinding.CheckPair(store, provider, worker);
        var due = await store.DueAsync(worker, limit, cancellationToken);
        if (due.Count > limit || due.Any(x => x.RunId == Guid.Empty || x.Ordinal <= 0 || x.Epoch < 0 ||
            x.WakeUtc == default || x.WakeUtc.Offset != TimeSpan.Zero) || due.DistinctBy(x => x.RunId).Count() != due.Count)
        {
            throw new ReleaseFailure("corrupt-signal");
        }
        var count = 0;
        ExceptionDispatchInfo? firstFailure = null;
        foreach (var head in due)
        {
            try
            {
                if (await DeliverAsync(head.RunId, cancellationToken) != null)
                {
                    count++;
                }
            }
            catch (ReleaseFailure failure) when (failure.Code is "claim-busy" or "stale-claim")
            {
                // Discovery conveys no ownership. Another worker may have acquired this run.
            }
            catch (ReleaseFailure failure) when (failure.Code is "corrupt-signal" or "corrupt-entry" or
                "invalid-checkpoint" or "signal-unconfirmed" or "signal-uncertain")
            {
                cancellationToken.ThrowIfCancellationRequested();
                firstFailure ??= ExceptionDispatchInfo.Capture(failure);
                SignalDiagnostics.Report(observe, new(Guid.NewGuid(), head.RunId, head.Ordinal, "repair", failure.Code));
                // A committed reservation already rotates its wake on release or expiry.
                await store.DeferAsync(worker, head, cancellationToken);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        firstFailure?.Throw();
        return count;
    }

    /// <summary>Reconciles the original ordinal before attempting a wake and settles only a verified successor.</summary>
    /// <param name="runId">Public identifier of a committed admission in this worker's scope.</param>
    /// <param name="cancellationToken">Cancels work without retracting the durable selection.</param>
    /// <returns>The applied disposition, or null when no provider action was required.</returns>
    public async Task<SignalReceipt?> DeliverAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (runId == Guid.Empty || worker.Scope != worker.Deployment.Manifest.Scope ||
            worker.Lease <= TimeSpan.Zero || worker.Lease > TimeSpan.FromHours(1))
        {
            throw new ReleaseFailure("deployment-mismatch");
        }

        PlacementBinding.CheckPair(store, provider, worker);
        var reservation = await store.ReserveAsync(worker, runId, cancellationToken);
        if (reservation == null)
        {
            return null;
        }
        CheckReservation(runId, reservation);
        var request = reservation.Request;
        using var telemetry = WorkflowTelemetry.Begin("signal", runId, request.Correlation, request.Cause,
            request.DeliveryId, operation: request.Operation, visit: request.VisitId);
        var attempted = false;
        var log = new SignalDiagnostics(request, observe);
        log.Emit("delivery", "pending");
        try
        {
            var plan = await DispatchPlan.RestoreAsync(worker, reservation.Selection, reader, _entry, cancellationToken);
            var entry = reservation.Selection.Metadata.Manifest.Slots.Count != 0;
            if (!plan.States.TryGetValue(request.State, out var source) ||
                !source.Transitions.TryGetValue(request.Signal, out var destination) ||
                entry && (_entry == null || request.State != plan.Start || request.Ordinal != 1 ||
                    request.Signal != _entry.Outcome || !plan.States[destination].IsTerminal) ||
                !entry && request.Signal == "cancel" && (request.State != "review" || destination != "cancelled" ||
                    !plan.States[destination].IsTerminal))
            {
                throw new ReleaseFailure("corrupt-signal");
            }

            var checkpoint = await provider.ObserveAsync(request, cancellationToken);
            if (checkpoint == null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var renewed = await store.RenewAsync(worker, reservation, cancellationToken);
                if (renewed == null || renewed.ExpiresUtc == default || renewed.ExpiresUtc.Offset != TimeSpan.Zero ||
                    renewed != reservation with
                    {
                        ExpiresUtc = renewed.ExpiresUtc
                    })
                {
                    throw new ReleaseFailure("stale-claim");
                }
                reservation = renewed;
                cancellationToken.ThrowIfCancellationRequested();
                attempted = true;
                await provider.WakeAsync(request, cancellationToken);
                log.Emit("wake", "submitted");
                telemetry?.Record("submitted");
                checkpoint = await provider.ObserveAsync(request, cancellationToken)
                    ?? throw new ReleaseFailure("signal-unconfirmed");
            }

            checkpoint.Verify(request);
            if (checkpoint.NextState != destination || checkpoint.Completed != plan.States[destination].IsTerminal)
            {
                throw new ReleaseFailure("invalid-checkpoint");
            }
            cancellationToken.ThrowIfCancellationRequested();
            attempted = true;
            var receipt = await store.SettleAsync(worker, reservation, checkpoint, cancellationToken);
            if (receipt.RunId != runId || receipt.Ordinal != request.Ordinal || receipt.Disposition != "applied" ||
                receipt.AcceptedUtc == default || receipt.AcceptedUtc.Offset != TimeSpan.Zero)
            {
                throw new ReleaseFailure("corrupt-signal");
            }
            log.Emit("delivery", "applied");
            telemetry?.Record(checkpoint.Completed ? "completed" : "applied");
            return receipt;
        }
        catch
        {
            try
            {
                await store.ReleaseAsync(worker, reservation, CancellationToken.None);
            }
            catch (ReleaseFailure)
            {
                // Expiry permits recovery of the same selection if ownership or a commit reply was lost.
            }
            log.Emit("delivery", "failed");
            telemetry?.Record(attempted ? "commit-uncertain" : "failed");
            throw;
        }
    }

    private void CheckReservation(Guid runId, SignalReservation reservation)
    {
        var request = reservation.Request;
        if (reservation.ClaimId == Guid.Empty || reservation.Generation <= 0 || reservation.ExpiresUtc == default ||
            reservation.ExpiresUtc.Offset != TimeSpan.Zero || request == null || request.RunId != runId ||
            request.DeliveryId == Guid.Empty || request.Ordinal <= 0 || !SignalWaitSpec.Hex(request.Reference, 32) ||
            !SignalWaitSpec.Hex(request.VisitId) || !SignalWaitSpec.Hex(request.InputDigest) ||
            !IngressMetadata.ValidId(request.Correlation) || request.Cause == null || !IngressMetadata.ValidId(request.Cause) ||
            string.IsNullOrWhiteSpace(request.Operation) || string.IsNullOrWhiteSpace(request.State) ||
            (reservation.Selection?.Metadata?.Manifest.Slots.Count > 0
                ? _entry == null || request.Signal != _entry.Outcome
                : !SignalWaitSpec.Supports(request.Signal)))
        {
            throw new ReleaseFailure("corrupt-signal");
        }
        if (request.Deployment != worker.Deployment || reservation.Selection?.Metadata?.Deployment != worker.Deployment ||
            reservation.Selection.Metadata.Digest != worker.ConfigurationDigest)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
    }
}
