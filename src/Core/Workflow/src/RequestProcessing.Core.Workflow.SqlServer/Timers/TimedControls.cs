using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Controls;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

namespace RequestProcessing.Core.Workflow.SqlServer.Timers;

/// <summary>Describes the first unsettled input independently of its provider application.</summary>
/// <param name="Ordinal">Original acceptance position.</param>
/// <param name="AcceptedUtc">Immutable catalog acceptance time.</param>
/// <param name="InputDigest">Fingerprint of the retained evidence.</param>
/// <param name="OwnerRevision">Verified owner revision when the head carries an eligible business outcome.</param>
/// <param name="OwnerOutcome">Corresponding installed result name, without the actor, target or input body.</param>
public sealed record PendingTaskEvidence(long Ordinal, DateTimeOffset AcceptedUtc, string InputDigest,
    long? OwnerRevision, string? OwnerOutcome);

public sealed partial class SqlTimedWorkflow
{
    /// <summary>Reads pending evidence for the trusted execution host without advancing the workflow.</summary>
    /// <remarks>
    /// Only the next input can be evaluated against the confirmed visit. Its owner evidence does not
    /// authorize a new decision or prove provider application. Keep this read off public control routes.
    /// </remarks>
    /// <param name="runId">Run on this exact execution placement.</param>
    /// <param name="cancellationToken">Cancels the protected read.</param>
    /// <returns>The ordered head, or null when every accepted input has settled.</returns>
    public Task<PendingTaskEvidence?> PendingEvidenceAsync(Guid runId, CancellationToken cancellationToken = default) =>
        registration.ExecuteGuardedAsync<PendingTaskEvidence?>(async db =>
        {
            var (run, state, _) = await OpenRunAsync(db, runId, cancellationToken);
            if (run.LastOrdinal == run.SettledOrdinal)
            {
                return null;
            }
            var (row, input, decision) = await EvaluateAsync(db, run, state, cancellationToken);
            var owner = decision.Signal != null && (plan.Task.Policy.Actions.Any(a => a.Value == input.Name) ||
                plan.Task.Policy.Inbound.Any(rule => rule.State == state.State && rule.Name == input.Name &&
                    rule.Kind is FactKind.Cancellation or FactKind.External));
            return new(row.Ordinal, row.AcceptedUtc, row.InputDigest, owner ? input.Revision : null, owner ? input.Name : null);
        }, cancellationToken);

    /// <summary>Locks the confirmed timed run before the control row in the caller's catalog transaction.</summary>
    /// <param name="db">Current control transaction.</param>
    /// <param name="expected">Catalog that owns this transaction.</param>
    /// <param name="installed">Execution worker under control.</param>
    /// <param name="runId">Run selected by the command.</param>
    /// <param name="token">Cancels the protected read.</param>
    /// <returns>Confirmed lifecycle, unresolved claim, queue bounds and verified occurrence.</returns>
    internal async Task<(bool Closed, bool Busy, long Last, long Settled, string Visit)> ControlCheckpointAsync(
        ReleaseCatalogDbContext db, ReleaseCatalogRegistration expected, StartWorker installed, Guid runId, CancellationToken token)
    {
        if (!ReferenceEquals(expected, registration) || installed != worker)
        {
            throw new ReleaseFailure("placement-mismatch");
        }
        var (run, state, _) = await OpenRunAsync(db, runId, token);
        // Lease expiry allows takeover of this head. It cannot disprove an outstanding native commit.
        return (state.Closed, run.ClaimId != null, run.LastOrdinal, run.SettledOrdinal, state.VisitId);
    }

    private async Task<bool> CanProcessAsync(ReleaseCatalogDbContext db, TimedRun run, CancellationToken token)
    {
        var gate = await SqlRunControls.GateAsync(db, scope, run.RunId, token);
        return gate switch
        {
            null or { Stage: "enabled" } => true,
            { Stage: "pauseRequested" } => run.ClaimId != null,
            { Stage: "draining" } => run.SettledOrdinal < gate.ThroughOrdinal,
            _ => false
        };
    }
}
