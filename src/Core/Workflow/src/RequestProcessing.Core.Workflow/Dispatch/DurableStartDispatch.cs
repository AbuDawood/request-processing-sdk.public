using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Telemetry;

namespace RequestProcessing.Core.Workflow.Dispatch;

/// <summary>Dispatches one verified admission or reconciles the previously authorized start.</summary>
/// <typeparam name="T">Historical Start input type understood by this worker.</typeparam>
/// <param name="worker">Installed worker and exact scoped deployment.</param>
/// <param name="store">Directory owning the admission, lease and immutable start facts.</param>
/// <param name="reader">Verified historical catalog reader for this directory.</param>
/// <param name="input">Retained reader for the admitted Start envelope.</param>
/// <param name="provider">Adapter for the installed executable and its committed observations.</param>
/// <param name="observe">Optional sink for scoped, redacted diagnostics.</param>
public sealed class DurableStartDispatch<T>(StartWorker worker, IStartDispatchStore store, IReleaseReader reader,
    WorkflowDataContract<T> input, IStartProvider provider, Action<StartObservation>? observe = null)
{
    private readonly VerifiedTimedPlan? _timed;
    private readonly LocalEntryProfile? _entry;

    /// <summary>Uses an independently installed local entry profile when the admitted release requires one.</summary>
    /// <param name="worker">Installed deployment and placement.</param>
    /// <param name="store">Durable evidence for this worker.</param>
    /// <param name="reader">Pinned historical catalog.</param>
    /// <param name="input">Original Start reader.</param>
    /// <param name="provider">Supervised provider adapter.</param>
    /// <param name="observe">Optional redacted observations.</param>
    /// <param name="localEntry">Verified installation, absent for ordinary deliveries.</param>
    public DurableStartDispatch(StartWorker worker, IStartDispatchStore store, IReleaseReader reader,
        WorkflowDataContract<T> input, IStartProvider provider, Action<StartObservation>? observe, LocalEntryProfile? localEntry)
        : this(worker, store, reader, input, provider, observe) => _entry = localEntry;

    /// <summary>Restores a verified timed deployment before preparing or observing an original start.</summary>
    /// <param name="worker">Installed worker and historical route selection.</param>
    /// <param name="store">Guarded start state on the admission catalog.</param>
    /// <param name="reader">Historical publication reader.</param>
    /// <param name="input">Original Start contract.</param>
    /// <param name="provider">Pinned provider for the selected executable.</param>
    /// <param name="observe">Optional redacted observations.</param>
    /// <param name="localEntry">Optional local operation installation.</param>
    /// <param name="timed">Optional timed installation.</param>
    public DurableStartDispatch(StartWorker worker, IStartDispatchStore store, IReleaseReader reader,
        WorkflowDataContract<T> input, IStartProvider provider, Action<StartObservation>? observe,
        LocalEntryProfile? localEntry, VerifiedTimedPlan? timed)
        : this(worker, store, reader, input, provider, observe, localEntry) => _timed = timed;

    /// <summary>Starts only on a newly committed authorization. Later deliveries may observe or return confirmed evidence.</summary>
    /// <param name="runId">Exact public run to recover within this worker's binding.</param>
    /// <param name="cancellationToken">Cancels pending work without retracting a committed authorization.</param>
    /// <returns>The original confirmed first visit.</returns>
    public async Task<StartConfirmation> DispatchAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (runId == Guid.Empty || worker.Scope != worker.Deployment.Manifest.Scope ||
            worker.Lease <= TimeSpan.Zero || worker.Lease > TimeSpan.FromHours(1))
        {
            throw new ReleaseFailure("deployment-mismatch");
        }

        PlacementBinding.CheckPair(store, provider, worker);
        var claim = await store.AcquireAsync(worker, runId, cancellationToken);
        CheckClaim(claim, runId);
        var log = new StartDiagnostics(runId, claim.Context.Occurrence, observe);
        using var telemetry = WorkflowTelemetry.Begin("dispatch", runId, claim.Context.Correlation,
            claim.Context.Occurrence.ToString("N"), log.DeliveryId);
        log.Emit("dispatch", "pending");
        try
        {
            var request = await RestoreAsync(claim, log.DeliveryId, cancellationToken);
            if (claim.Confirmation is { } cached)
            {
                Verify(request, cached);
                log.Emit("dispatch", "confirmed");
                telemetry?.Record("confirmed");
                return cached;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await provider.PrepareAsync(request, cancellationToken);
            var renewed = await store.RenewAsync(worker, claim, cancellationToken);
            if (renewed is null || renewed.ExpiresUtc == default || renewed.ExpiresUtc.Offset != TimeSpan.Zero ||
                renewed != claim with
                {
                    ExpiresUtc = renewed.ExpiresUtc
                })
            {
                throw new ReleaseFailure("stale-claim");
            }
            claim = renewed;

            if (claim.Reference is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await store.AuthorizeAsync(worker, claim, request.Reference, cancellationToken);
                claim = claim with
                {
                    Reference = request.Reference
                };
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await provider.StartAsync(request, cancellationToken);
                }
                finally
                {
                    // A synchronous observer must never delay the handoff after authorization.
                    log.Emit("send", "authorized");
                    telemetry?.Record("authorized");
                }
            }
            else
            {
                log.Emit("reconcile", "pending");
                telemetry?.Record("reconcile");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var confirmation = await provider.ObserveAsync(request, cancellationToken)
                ?? throw new ReleaseFailure("start-unconfirmed");
            cancellationToken.ThrowIfCancellationRequested();
            Verify(request, confirmation);
            await store.ConfirmAsync(worker, claim, confirmation, cancellationToken);
            log.Emit("dispatch", "confirmed");
            telemetry?.Record("confirmed");
            return confirmation;
        }
        catch
        {
            log.Emit("dispatch", "failed");
            telemetry?.Record(claim.Reference == null ? "failed" : "commit-uncertain");
            if (claim.Confirmation is null)
            {
                try
                {
                    await store.ReleaseAsync(worker, claim, CancellationToken.None);
                }
                catch (ReleaseFailure)
                {
                    // Preserve the primary fault. Expiry permits fenced recovery even after a lost acknowledgement.
                }
            }
            throw;
        }
    }

    private void CheckClaim(StartClaim claim, Guid runId)
    {
        if (claim?.Admission is not
            {
                Receipt: not null, Identity: not null, Binding: not null,
                Selection: { Metadata: not null, Receipt: not null }
            } admission)
        {
            throw new ReleaseFailure("corrupt-start");
        }
        if (admission.Receipt.RunId != runId || admission.Identity.Scope != worker.Scope ||
            admission.Binding.Placement != worker.Placement || admission.Selection.Metadata.Deployment != worker.Deployment ||
            admission.Selection.Metadata.Digest != worker.ConfigurationDigest)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        // The database owns the clock. Here we check only the shape of a live lease or a closed receipt.
        var validLease = claim.Confirmation is null
            ? claim.ClaimId != Guid.Empty && claim.ExpiresUtc != default
            : claim.ClaimId == Guid.Empty && claim.ExpiresUtc == default && claim.Reference != null;
        var origin = claim.Context;
        if (!validLease || claim.ExpiresUtc.Offset != TimeSpan.Zero || claim.Generation <= 0 || origin is null ||
            origin.Occurrence == Guid.Empty || !IngressMetadata.ValidId(origin.Correlation) ||
            origin.Cause != null && !IngressMetadata.ValidId(origin.Cause) ||
            claim.Reference != null && claim.Reference != claim.ProviderReference())
        {
            throw new ReleaseFailure("corrupt-start");
        }
    }

    private async Task<StartRequest> RestoreAsync(StartClaim claim, Guid deliveryId, CancellationToken token)
    {
        var admission = claim.Admission;
        var selection = admission.Selection;
        var manifest = selection.Metadata.Manifest;
        var route = manifest.Route;
        if (route.Scope != worker.Scope || route.Purpose != admission.Purpose)
        {
            throw new ReleaseFailure("corrupt-start");
        }
        var plan = await DispatchPlan.RestoreAsync(worker, selection, reader, _entry, token, _timed);
        var pin = selection.Metadata.Deployment;
        if (plan.States[plan.Start].IsTerminal)
        {
            throw new ReleaseFailure("unsupported-start");
        }
        var payload = admission.ReadInput(input);
        return new(admission.Receipt.RunId, claim.ProviderReference(), pin, plan, payload.Digest,
            claim.Context, deliveryId)
        {
            Origin = PlacementOrigin.From(claim)
        };
    }

    private static void Verify(StartRequest request, StartConfirmation confirmation)
    {
        confirmation.Verify(request.Reference);
        if (confirmation.State != request.Plan.Start)
        {
            throw new ReleaseFailure("invalid-confirmation");
        }
    }
}

/// <summary>Checks a worker's historical graph before preparing a start or applying a result.</summary>
internal static class DispatchPlan
{
    /// <summary>Verifies the retained activation and the corresponding immutable artifact.</summary>
    /// <param name="worker">Trusted scope, placement and deployment.</param>
    /// <param name="selection">Original activation.</param>
    /// <param name="reader">Historical catalog.</param>
    /// <param name="entry">Optional installed local profile.</param>
    /// <param name="timed">Exact installed timed release, absent for ordinary signal delivery.</param>
    /// <param name="token">Cancellation of catalog reads.</param>
    /// <returns>The exact executable graph selected by the admitted deployment.</returns>
    internal static async Task<WorkflowPlan> RestoreAsync(StartWorker worker, ConfiguredSelection selection,
        IReleaseReader reader, LocalEntryProfile? entry, CancellationToken token, VerifiedTimedPlan? timed = null)
    {
        var route = selection.Metadata.Manifest.Route;
        var metadata = ActivationMetadata.Restore(route, selection.Receipt, worker.ConfigurationDigest, selection.Metadata.Encode(), entry, timed);
        var pin = metadata.Deployment;
        if (pin != worker.Deployment || route.Scope != worker.Scope)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        if (metadata.IsTimed)
        {
            if (timed == null || reader is not DurableReleaseCatalog timedCatalog || timed.Deployment != pin)
            {
                throw new ReleaseFailure("deployment-mismatch");
            }
            return (await timedCatalog.ReadTimedAsync(timed, token)).Graph;
        }
        if (metadata.Manifest.Slots.Count != 0)
        {
            if (entry == null || reader is not DurableReleaseCatalog catalog)
            {
                throw new ReleaseFailure("unsupported-reader");
            }
            if (entry.Deployment != pin || entry.Manifest.Reference != pin.Manifest)
            {
                throw new ReleaseFailure("deployment-mismatch");
            }
            var installed = await catalog.ReadLocalEntryAsync(entry, pin.ReleaseDigest, token);
            return installed.Graph;
        }
        var activation = await new ActivationGate(reader).CheckAsync(route, pin.Target, pin.ReleaseDigest,
            metadata.Manifest, pin.Manifest, token);
        return activation.Release.Plan;
    }
}
