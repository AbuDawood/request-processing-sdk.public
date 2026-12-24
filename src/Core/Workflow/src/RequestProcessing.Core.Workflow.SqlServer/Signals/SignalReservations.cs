using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Controls;
using RequestProcessing.Core.Workflow.SqlServer.Entries;
using RequestProcessing.Core.Workflow.Events;
using RequestProcessing.Core.Workflow.SqlServer.Events;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Placement;
using RequestProcessing.Core.Workflow.SqlServer.Releases;
using Inbox = RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.SignalInput;

namespace RequestProcessing.Core.Workflow.SqlServer.Signals;

/// <summary>Fences the oldest unsettled input under the current worker's database-clock ownership.</summary>
internal sealed partial class SqlSignalStore
{
    private enum Change
    {
        Reserve,
        Renew,
        Release,
        Settle
    }

    /// <summary>Filters the due index by live eligibility before limiting confirmed or expiring work.</summary>
    /// <param name="worker">Exact deployment, scope and group to inspect.</param>
    /// <param name="limit">Maximum result size from one to one hundred.</param>
    /// <param name="cancellationToken">Cancels discovery.</param>
    /// <returns>Runs requiring an independent guarded reservation.</returns>
    public Task<IReadOnlyList<SignalCandidate>> DueAsync(StartWorker worker, int limit, CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync<IReadOnlyList<SignalCandidate>>(async db =>
        {
            if (limit is < 1 or > 100)
            {
                throw new ArgumentOutOfRangeException(nameof(limit));
            }
            var scope = SqlReleaseStore.Address(worker.Scope);
            var starts = Dispatches(db, Binding, worker, execution: true);
            var now = await NowAsync(db, cancellationToken);
            return await db.Set<SignalWork>().Where(x => x.ScopeId == scope &&
                x.GroupId == worker.Placement.GroupId && x.Generation == worker.Placement.Generation &&
                x.ConfigurationDigest == worker.ConfigurationDigest && x.WakeUtc <= now &&
                !db.Set<RunControl>().Any(gate => gate.ScopeId == x.ScopeId && gate.RunId == x.RunId && gate.Stage != "enabled" &&
                    !(gate.Stage == "draining" && x.SettledOrdinal < gate.ThroughOrdinal) &&
                    !(gate.Stage == "pauseRequested" && db.Set<SignalFact>().Any(f => f.ScopeId == x.ScopeId &&
                        f.RunId == x.RunId && f.Ordinal == x.SettledOrdinal + 1 && f.Stage == "reserved"))) &&
                db.Set<PurposeAdmission>().Any(a => a.ScopeId == x.ScopeId && a.RunId == x.RunId &&
                    a.GroupId == x.GroupId && a.Generation == x.Generation && a.ConfigurationDigest == x.ConfigurationDigest) &&
                db.Set<GroupGeneration>().Any(g => g.ScopeId == x.ScopeId && g.GroupId == x.GroupId &&
                    g.Generation == x.Generation && (g.State == "Active" || g.State == "Draining")) &&
                starts.Any(start => start.ScopeId == x.ScopeId && start.RunId == x.RunId &&
                    db.Set<GroupEligibility>().Any(member => member.ScopeId == x.ScopeId && member.GroupId == x.GroupId &&
                        member.Generation == x.Generation && member.ConfigurationDigest == x.ConfigurationDigest &&
                        member.Tenant == (start.Tenant ?? "") && member.Workload == (start.Workload ?? "") && member.Allowed)) &&
                (db.Set<StartDispatchFact>().Any(f => f.ScopeId == x.ScopeId && f.RunId == x.RunId && f.Stage == "confirmed") ||
                 db.Set<Inbox>().Any(i => i.ScopeId == x.ScopeId && i.RunId == x.RunId &&
                    i.Ordinal == x.SettledOrdinal + 1 && i.ExpiresUtc <= now)))
                .OrderBy(x => x.WakeUtc).ThenBy(x => x.RunId).Take(limit)
                .Select(x => new SignalCandidate(x.RunId, x.SettledOrdinal + 1, x.Epoch, x.WakeUtc!.Value))
                .ToArrayAsync(cancellationToken);
        }, cancellationToken);

    /// <summary>Requeues a failed inspection using the observed head and database clock.</summary>
    /// <param name="worker">Exact installation that observed the failure.</param>
    /// <param name="candidate">Unchanged due head without a live claim.</param>
    /// <param name="cancellationToken">Cancels a pending update.</param>
    /// <returns>Completion without changing the ordinal or ownership epoch. Only expired ownership is cleared.</returns>
    public Task DeferAsync(StartWorker worker, SignalCandidate candidate, CancellationToken cancellationToken) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            if (Binding is { } binding)
            {
                // Recheck the original role and assignment before postponing another attempt.
                binding.Demand(worker, execution: true);
                var history = await LoadAsync(db, worker.Scope, candidate.RunId, null, execution: true, cancellationToken);
                await CheckWorkerAsync(db, worker, history, cancellationToken);
            }
            return await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE [workflow_publication].[SignalWork]
                SET [WakeUtc]=DATEADD(second,1,SYSUTCDATETIME()), [ClaimId]=NULL, [LeaseUntilUtc]=NULL
                WHERE [ScopeId]={SqlReleaseStore.Address(worker.Scope)} AND [RunId]={candidate.RunId}
                  AND [GroupId]={worker.Placement.GroupId} AND [Generation]={worker.Placement.Generation}
                  AND [ConfigurationDigest]={worker.ConfigurationDigest} AND [Epoch]={candidate.Epoch}
                  AND [WakeUtc]={candidate.WakeUtc} AND [WakeUtc]<=SYSUTCDATETIME()
                  AND [SettledOrdinal]={candidate.Ordinal - 1} AND [LastOrdinal]>[SettledOrdinal]
                  AND ([ClaimId] IS NULL OR [LeaseUntilUtc]<=SYSUTCDATETIME())
                """, cancellationToken);
        }, cancellationToken);

    /// <summary>Reserves the current head or settles one ineligible fact without waking the provider.</summary>
    /// <param name="worker">Installed worker and lease.</param>
    /// <param name="runId">Original public run.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>The selected input and fresh lease, or null when no wake is due.</returns>
    public async Task<SignalReservation?> ReserveAsync(StartWorker worker, Guid runId, CancellationToken cancellationToken) =>
        (await ApplyAsync(worker, runId, Change.Reserve, null, null, cancellationToken)).Reservation;

    /// <summary>Revalidates the same selection and extends a live lease before a wake.</summary>
    /// <param name="worker">Installed worker and lease.</param>
    /// <param name="reservation">Current owner and selection.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>The original reservation with the database expiry updated.</returns>
    public async Task<SignalReservation> RenewAsync(StartWorker worker, SignalReservation reservation,
        CancellationToken cancellationToken) =>
        (await ApplyAsync(worker, reservation.Request.RunId, Change.Renew, reservation, null, cancellationToken)).Reservation!;

    /// <summary>Records the committed successor while the same owner still controls the head.</summary>
    /// <param name="worker">Installed worker and lease.</param>
    /// <param name="reservation">Current owner and selection.</param>
    /// <param name="checkpoint">Verified native transition.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>The application disposition with original acceptance time.</returns>
    public async Task<SignalReceipt> SettleAsync(StartWorker worker, SignalReservation reservation,
        SignalCheckpoint checkpoint, CancellationToken cancellationToken) =>
        (await ApplyAsync(worker, reservation.Request.RunId, Change.Settle, reservation, checkpoint, cancellationToken)).Receipt!;

    /// <summary>Ends live ownership and leaves the same selection available for reconciliation.</summary>
    /// <param name="worker">Installed worker and lease.</param>
    /// <param name="reservation">Current owner and selection.</param>
    /// <param name="cancellationToken">Cancels uncommitted work.</param>
    /// <returns>Completion of the fenced release.</returns>
    public Task ReleaseAsync(StartWorker worker, SignalReservation reservation, CancellationToken cancellationToken) =>
        ApplyAsync(worker, reservation.Request.RunId, Change.Release, reservation, null, cancellationToken);

    private Task<(SignalReservation? Reservation, SignalReceipt? Receipt)> ApplyAsync(StartWorker worker, Guid run,
        Change change, SignalReservation? claim, SignalCheckpoint? checkpoint, CancellationToken token) =>
        registration.ExecuteGuardedAsync<(SignalReservation?, SignalReceipt?)>(async db =>
        {
            if (worker.Lease <= TimeSpan.Zero || worker.Lease > TimeSpan.FromHours(1))
            {
                throw new ReleaseFailure("invalid-lease");
            }
            Binding?.Demand(worker, execution: true);
            var acquire = change == Change.Reserve;
            var scope = SqlReleaseStore.Address(worker.Scope);
            var work = await LockAsync(db, scope, run, token);
            if (work == null)
            {
                return acquire ? default : throw new ReleaseFailure("stale-claim");
            }
            var history = await LoadAsync(db, worker.Scope, run, work, execution: true, token);
            await CheckWorkerAsync(db, worker, history, token);
            var now = await NowAsync(db, token);
            if (acquire)
            {
                if (work.LeaseUntilUtc > now)
                {
                    throw new ReleaseFailure("claim-busy");
                }
                if (work.LastOrdinal == work.SettledOrdinal)
                {
                    return default;
                }
            }
            else if (claim == null || work.ClaimId != claim.ClaimId || work.Epoch != claim.Generation ||
                work.LeaseUntilUtc != claim.ExpiresUtc || work.LeaseUntilUtc <= now)
            {
                throw new ReleaseFailure("stale-claim");
            }

            var ordinal = checked(work.SettledOrdinal + 1);
            var input = await db.Set<Inbox>().FindAsync([scope, run, ordinal], token) ?? throw new ReleaseFailure("corrupt-signal");
            var wait = await VerifyAsync(db, input, history, token);
            var facts = db.Set<SignalFact>();
            await EntryEvidence.CheckResultAsync(db, history, wait, token);
            var reserved = await facts.FindAsync([scope, run, ordinal, "reserved"], token);
            if (acquire || change == Change.Renew)
            {
                var gate = await SqlRunControls.GateAsync(db, scope, run, token);
                if (gate is { Stage: not "enabled" } && !(gate.Stage == "draining" && ordinal <= gate.ThroughOrdinal) &&
                    !(gate.Stage == "pauseRequested" && reserved != null))
                {
                    return acquire ? default : throw new ReleaseFailure("control-held");
                }
            }
            var initial = history.Start.Confirmation;
            var expired = input.ExpiresUtc <= (history.ConfirmedUtc ?? now);
            if (initial == null && !expired)
            {
                return default;
            }

            var latest = await LatestAsync(db, work, history, token);
            var visit = latest?.NextVisitId ?? initial?.VisitId ?? wait.Target.Visit;
            var state = latest?.NextState ?? initial?.State ?? "pending";
            var target = wait.IsInitial ? initial?.VisitId : wait.Target.Visit;
            var stale = visit != target || latest?.Completed == true;
            var destination = expired || stale ? null : await DestinationAsync(db, scope, worker.Deployment, state, wait.Signal, history.Entry, token);
            if (destination == null)
            {
                if (!acquire || reserved != null)
                {
                    throw new ReleaseFailure("corrupt-signal");
                }
                var disposition = expired ? "expired" : stale ? "stale" : "unhandled";
                facts.Add(Fact(input, disposition, visit, state, now));
                await FenceAsync(db, work, now, null, work.Epoch, null, true, true, token);
                return default;
            }

            if (reserved == null)
            {
                if (!acquire || work.ClaimId != null)
                {
                    throw new ReleaseFailure("corrupt-signal");
                }
                reserved = Fact(input, "reserved", visit, state, now);
                facts.Add(reserved);
            }
            CheckFact(reserved, input, visit, state);
            var id = acquire ? Guid.NewGuid() : work.ClaimId!.Value;
            var epoch = acquire ? checked(work.Epoch + 1) : work.Epoch;
            var request = Request(history, input, wait, reserved, id);
            var selection = history.Start.Admission.Selection;
            if (claim != null && (claim.Request != request || claim.Selection.Receipt != selection.Receipt ||
                claim.Selection.Guard != selection.Guard || claim.Selection.Metadata.Deployment != selection.Metadata.Deployment))
            {
                throw new ReleaseFailure("stale-claim");
            }
            if (change == Change.Settle)
            {
                if (checkpoint == null || checkpoint.NextState != destination.Value.State ||
                    checkpoint.Completed != destination.Value.Terminal || await facts.AnyAsync(x =>
                        x.ScopeId == scope && x.RunId == run && x.Stage == "reserved" && x.VisitId == checkpoint.NextVisitId, token))
                {
                    throw new ReleaseFailure("invalid-checkpoint");
                }
                checkpoint.Verify(request);
                facts.Add(Fact(input, "applied", visit, state, now, checkpoint));
                if (checkpoint.Completed)
                {
                    var context = history.Start.Context;
                    await SqlWorkflowEvents.PublishAsync(db, registration.Events, history.Start.Admission, context.Tenant,
                        context.Correlation, context.Occurrence, now,
                        static (runId, release) => new RunCompletedV1(runId, release), token);
                }
            }

            var close = change is Change.Release or Change.Settle;
            var until = now.Add(worker.Lease);
            await FenceAsync(db, work, now, close ? null : id, epoch, close ? null : until, acquire, change == Change.Settle, token);
            return change switch
            {
                Change.Reserve => (new SignalReservation(id, epoch, until, request, selection), null),
                Change.Renew => (claim! with { ExpiresUtc = until }, null),
                Change.Settle => (null, new SignalReceipt(run, ordinal, input.AcceptedUtc, "applied")),
                _ => default
            };
        }, token);

    /// <summary>Rechecks current placement and exact executable for signal and local entry workers.</summary>
    /// <param name="db">Guarded catalog transaction.</param>
    /// <param name="worker">Installed worker and authorized placement.</param>
    /// <param name="history">Independently restored admission, deployment and original scope.</param>
    /// <param name="token">Cancels pending verification.</param>
    /// <returns>Completion with shared membership protection through commit.</returns>
    internal static async Task CheckWorkerAsync(ReleaseCatalogDbContext db, StartWorker worker, History history,
        CancellationToken token)
    {
        var start = history.Start;
        if (start.Admission.Binding.Placement != worker.Placement)
        {
            throw new ReleaseFailure("placement-forbidden");
        }
        var metadata = start.Admission.Selection.Metadata;
        if (metadata.Deployment != worker.Deployment || metadata.Digest != worker.ConfigurationDigest ||
            metadata.Manifest.Slots.Count != 0 && history.Entry == null)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        var membership = new PlacementRequest(worker.Scope, worker.Deployment.Target.Id, start.Context.Tenant, start.Context.Workload);
        await SqlPlacementReader.CheckAsync(db, membership, worker.Placement, metadata.Digest, true, token);
    }

    private static async Task<(string State, bool Terminal)?> DestinationAsync(ReleaseCatalogDbContext db, string scope,
        DeploymentPin pin, string state, string signal, VerifiedEntryPlan? entry, CancellationToken token)
    {
        if (entry != null)
        {
            if (state != entry.RequestState || signal != entry.Outcome || entry.Graph.Digest != pin.ReleaseDigest ||
                !entry.Graph.States[state].Transitions.TryGetValue(signal, out var target) || !entry.Graph.States[target].IsTerminal)
            {
                throw new ReleaseFailure("corrupt-signal");
            }
            return (target, true);
        }
        var row = await db.Set<PublishedArtifact>().Where(x => x.ScopeId == scope &&
            x.ReleaseId == pin.Target.Id && x.ReleaseVersion == pin.Target.Version)
            .Select(x => new { x.Source, x.Format }).SingleOrDefaultAsync(token);
        var plan = row == null ? null : new WorkflowCompiler().Compile(row.Source, row.Format).Plan;
        if (plan == null || plan.Digest != pin.ReleaseDigest || !plan.States.TryGetValue(state, out var source))
        {
            throw new ReleaseFailure("corrupt-signal");
        }
        if (!source.Transitions.TryGetValue(signal, out var next))
        {
            return null;
        }
        var terminal = plan.States[next].IsTerminal;
        return signal == "cancel" && (state != "review" || next != "cancelled" || !terminal)
            ? null : (next, terminal);
    }

    private static async Task FenceAsync(ReleaseCatalogDbContext db, SignalWork work, DateTimeOffset now,
        Guid? owner, long epoch, DateTimeOffset? until, bool acquire, bool settle, CancellationToken token)
    {
        await db.SaveChangesAsync(token);
        var settled = settle ? work.SettledOrdinal + 1 : work.SettledOrdinal;
        DateTimeOffset? wake = settled == work.LastOrdinal ? null : until ?? now;
        // A lease that expired during verification rolls back the appended facts as well.
        var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE [workflow_publication].[SignalWork]
            SET [ClaimId]={owner}, [Epoch]={epoch}, [LeaseUntilUtc]={until}, [WakeUtc]={wake}, [SettledOrdinal]={settled}
            WHERE [ScopeId]={work.ScopeId} AND [RunId]={work.RunId} AND [Epoch]={work.Epoch}
              AND [SettledOrdinal]={work.SettledOrdinal} AND ({owner == null}=1 OR {until ?? now}>SYSUTCDATETIME())
              AND (({acquire}=1 AND ([ClaimId] IS NULL OR [LeaseUntilUtc]<=SYSUTCDATETIME()))
                  OR ({acquire}=0 AND [ClaimId]={work.ClaimId} AND [LeaseUntilUtc]>SYSUTCDATETIME()))
            """, token);
        token.ThrowIfCancellationRequested();
        if (affected != 1)
        {
            throw new ReleaseFailure("stale-claim");
        }
    }
}
