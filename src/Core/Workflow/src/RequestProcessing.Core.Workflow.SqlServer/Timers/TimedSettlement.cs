using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

namespace RequestProcessing.Core.Workflow.SqlServer.Timers;

public sealed partial class SqlTimedWorkflow
{
    /// <summary>Processes the oldest accepted input, observing any original native commitment before waking it.</summary>
    /// <param name="runId">Public run in the installed scope.</param>
    /// <param name="cancellationToken">Cancels pending work. A later worker can recover an interrupted claim.</param>
    /// <returns>The committed receipt or null when no input is claimable.</returns>
    public async Task<TaskInputReceipt?> ProcessAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var claim = await AcquireAsync(runId, cancellationToken);
        if (claim == null)
        {
            return null;
        }
        SignalCheckpoint? proof = null;
        if (claim.Request is { } request)
        {
            // Outside every replayable catalog transaction. A native commit may precede a lost reply.
            proof = await provider.ObserveAsync(request, cancellationToken);
            if (proof == null)
            {
                if (!await RenewAsync(claim, cancellationToken))
                {
                    throw new ReleaseFailure("stale-claim");
                }
                await provider.WakeAsync(request, cancellationToken);
                proof = await provider.ObserveAsync(request, cancellationToken)
                    ?? throw new ReleaseFailure("signal-unconfirmed");
            }
            proof.Verify(request);
        }
        return await SettleAsync(claim, proof, cancellationToken);
    }

    private Task<TaskInputReceipt> SettleAsync(Claim claim, SignalCheckpoint? proof, CancellationToken token) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            var (run, before, _) = await OpenRunAsync(db, claim.RunId, token);
            DemandClaim(run, claim);
            if (!await CanProcessAsync(db, run, token))
            {
                throw new ReleaseFailure("control-held");
            }
            var (row, input, decision) = await EvaluateAsync(db, run, before, token);
            if (decision.Digest != claim.Digest || decision.Signal != claim.Request?.Signal ||
                (proof == null) != (claim.Request == null))
            {
                throw new ReleaseFailure("invalid-checkpoint");
            }
            var after = proof == null ? decision.Snapshot : flow.Confirm(decision, claim.Request!, proof);
            var now = await NowAsync(db, token);
            var changed = after.VisitId != before.VisitId;
            if (changed || row.Timer)
            {
                var active = await db.Set<TimedWait>().Where(x => x.ScopeId == scope && x.RunId == claim.RunId &&
                    x.VisitId == before.VisitId && x.RetiredUtc == null && (changed || x.EnqueuedOrdinal == row.Ordinal))
                    .OrderBy(x => x.Name).ToListAsync(token);
                foreach (var wait in active)
                {
                    wait.RetiredUtc = now;
                }
            }

            if (row.Timer && decision.Status == "applied" && !changed)
            {
                var timer = plan.Task.Timers[input.Name];
                if (timer.Target != null)
                {
                    throw new ReleaseFailure("invalid-checkpoint");
                }
                // Returning to the same assignment during one cycle must not issue a second reminder.
                var operation = Hash(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    before.PlanDigest,
                    before.RunId,
                    before.Activation,
                    timer.Name,
                    timer.Request
                }));
                if (await db.Set<TimedIntent>().FindAsync([scope, run.RunId, operation], token) == null)
                {
                    AddIntent(db, run, new(operation, timer.Request, before.VisitId, before.Activation,
                        before.AssignmentFloor, plan.Task.Bindings.Links[timer.Request].Binding), row.Ordinal, now);
                }
            }
            if (changed)
            {
                Register(db, plan, run, after);
            }
            if (after.Pending is { } pending && pending.Operation != before.Pending?.Operation)
            {
                AddIntent(db, run, pending, row.Ordinal, now);
            }
            row.Disposition = decision.Status;
            row.Evidence = JsonSerializer.SerializeToUtf8Bytes(new
            {
                decision.Digest,
                proof,
                settledUtc = now
            });
            run.Snapshot = JsonSerializer.SerializeToUtf8Bytes(after);
            run.SnapshotDigest = Hash(run.Snapshot);
            await db.SaveChangesAsync(token);

            // Recheck the ownership fence after writing dependents. A failed update rolls back the entire decision.
            var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE [workflow_publication].[TimedRuns]
                SET [ClaimId]=NULL, [LeaseUntilUtc]=NULL, [SettledOrdinal]={claim.Ordinal}
                WHERE [ScopeId]={scope} AND [RunId]={claim.RunId} AND [Epoch]={claim.Epoch} AND [ClaimId]={claim.Id}
                  AND [SettledOrdinal]={claim.Ordinal - 1} AND [LeaseUntilUtc]>SYSUTCDATETIME()
                """, token);
            if (affected != 1)
            {
                throw new ReleaseFailure("stale-claim");
            }
            return Receipt(row);
        }, token);

    private static void Register(ReleaseCatalogDbContext db, VerifiedTimedPlan plan, TimedRun run, TimedTaskSnapshot state)
    {
        foreach (var clock in state.Timers.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            var rule = plan.Task.Timers[clock.Name];
            db.Add(new TimedWait
            {
                ScopeId = run.ScopeId,
                RunId = run.RunId,
                VisitId = state.VisitId,
                Name = clock.Name,
                AnchorUtc = clock.AnchorUtc,
                DueUtc = clock.DueUtc,
                RuleDigest = rule.Digest
            });
        }
    }

    private static void AddIntent(ReleaseCatalogDbContext db, TimedRun run, TimedTaskRequest request,
        long ordinal, DateTimeOffset now) =>
        db.Add(new TimedIntent
        {
            ScopeId = run.ScopeId,
            RunId = run.RunId,
            Ordinal = ordinal,
            Operation = request.Operation,
            Slot = request.Slot,
            VisitId = request.VisitId,
            Activation = request.Activation,
            Revision = request.Revision,
            CreatedUtc = now
        });
}
