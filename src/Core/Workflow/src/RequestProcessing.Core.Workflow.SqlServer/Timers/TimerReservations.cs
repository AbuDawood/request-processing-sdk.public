using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Signals;

namespace RequestProcessing.Core.Workflow.SqlServer.Timers;

public sealed partial class SqlTimedWorkflow
{
    /// <summary>Queues due waits by absolute instant then ordinal name, under the same run lock as host input.</summary>
    /// <param name="limit">Maximum number of waits in this scheduling pass, from one through one hundred.</param>
    /// <param name="cancellationToken">Cancels a pass before commit.</param>
    /// <returns>The number of newly committed wakes. Competing passes may see the same due index.</returns>
    public Task<int> QueueDueAsync(int limit, CancellationToken cancellationToken = default) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            var runs = Eligible(db, limit);
            var now = await NowAsync(db, cancellationToken);
            var waits = await db.Set<TimedWait>().Where(wait => wait.ScopeId == scope && wait.RetiredUtc == null &&
                    wait.EnqueuedOrdinal == null && wait.DueUtc <= now &&
                    runs.Any(run => run.RunId == wait.RunId))
                .OrderBy(wait => wait.DueUtc).ThenBy(wait => wait.Name).ThenBy(wait => wait.RunId)
                .Take(limit).ToArrayAsync(cancellationToken);
            foreach (var wait in waits)
            {
                var (run, state, _) = await OpenRunAsync(db, wait.RunId, cancellationToken);
                var clock = state.Timers.SingleOrDefault(x => x.Name == wait.Name);
                if (clock == null || wait.VisitId != state.VisitId || wait.AnchorUtc != clock.AnchorUtc ||
                    wait.DueUtc != clock.DueUtc || !plan.Task.Timers.TryGetValue(wait.Name, out var timer) ||
                    wait.RuleDigest != timer.Digest)
                {
                    throw new ReleaseFailure("corrupt-timer");
                }
                var id = Hash(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    wait.RunId,
                    wait.VisitId,
                    wait.Name
                }));
                var wake = new TimedTaskInput(id, wait.Name, wait.VisitId, state.Activation);
                wait.EnqueuedOrdinal = Append(db, run, MessageKey(wake), JsonSerializer.SerializeToUtf8Bytes(wake), true, now).Ordinal;
            }
            await db.SaveChangesAsync(cancellationToken);
            return waits.Length;
        }, cancellationToken);

    /// <summary>Finds accepted heads that may be processed or recovered by this exact execution worker.</summary>
    /// <param name="limit">Maximum number of runs to return, from one through one hundred.</param>
    /// <param name="cancellationToken">Cancels a pending query.</param>
    /// <returns>Run identities in acceptance order. A claim still rechecks the head and term.</returns>
    public Task<IReadOnlyList<Guid>> PendingAsync(int limit, CancellationToken cancellationToken = default) =>
        registration.ExecuteGuardedAsync<IReadOnlyList<Guid>>(async db =>
        {
            var runs = Eligible(db, limit);
            var now = await NowAsync(db, cancellationToken);
            return await (from run in runs
                          join input in db.Set<TimedInput>() on new
                          {
                              run.ScopeId,
                              run.RunId
                          } equals new
                          {
                              input.ScopeId,
                              input.RunId
                          }
                          where input.Ordinal == run.SettledOrdinal + 1 && (run.LeaseUntilUtc == null || run.LeaseUntilUtc <= now)
                          // Keep in step with CanProcessAsync. Scheduling notices remains independent of application.
                          where !db.Set<RunControl>().Any(control => control.ScopeId == run.ScopeId && control.RunId == run.RunId &&
                              control.Stage != "enabled" && !(control.Stage == "pauseRequested" && run.ClaimId != null) &&
                              !(control.Stage == "draining" && input.Ordinal <= control.ThroughOrdinal))
                          orderby input.AcceptedUtc, run.RunId
                          select run.RunId).Take(limit).ToArrayAsync(cancellationToken);
        }, cancellationToken);

    private IQueryable<TimedRun> Eligible(ReleaseCatalogDbContext db, int limit)
    {
        if (limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }
        var starts = SqlSignalStore.Dispatches(db, Binding, worker, true);
        return db.Set<TimedRun>().Where(x => x.ScopeId == scope && x.GroupId == worker.Placement.GroupId &&
            x.Generation == worker.Placement.Generation && x.ConfigurationDigest == worker.ConfigurationDigest &&
            db.Set<PurposeAdmission>().Any(a => a.ScopeId == x.ScopeId && a.RunId == x.RunId &&
                a.GroupId == x.GroupId && a.Generation == x.Generation && a.ConfigurationDigest == x.ConfigurationDigest) &&
            db.Set<GroupGeneration>().Any(g => g.ScopeId == x.ScopeId && g.GroupId == x.GroupId &&
                g.Generation == x.Generation && (g.State == "Active" || g.State == "Draining")) &&
            starts.Any(s => s.ScopeId == x.ScopeId && s.RunId == x.RunId &&
                db.Set<GroupEligibility>().Any(m => m.ScopeId == x.ScopeId && m.GroupId == x.GroupId &&
                    m.Generation == x.Generation && m.ConfigurationDigest == x.ConfigurationDigest &&
                    m.Tenant == (s.Tenant ?? "") && m.Workload == (s.Workload ?? "") && m.Allowed)));
    }

    private sealed record Claim(Guid RunId, Guid Id, long Epoch, long Ordinal, string Digest, SignalRequest? Request);

    private Task<Claim?> AcquireAsync(Guid runId, CancellationToken token) =>
        registration.ExecuteGuardedAsync<Claim?>(async db =>
        {
            var (run, state, start) = await OpenRunAsync(db, runId, token);
            var now = await NowAsync(db, token);
            if (run.SettledOrdinal == run.LastOrdinal || run.LeaseUntilUtc > now || !await CanProcessAsync(db, run, token))
            {
                return null;
            }
            var (row, _, decision) = await EvaluateAsync(db, run, state, token);
            SignalRequest? request = null;
            if (decision.Signal is { } signal)
            {
                var operation = Hash(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    runId,
                    row.Ordinal,
                    decision.Digest
                }));
                request = new SignalRequest(runId, state.Reference, worker.Deployment, state.Visit, state.VisitId,
                    state.State, signal, operation, start.Context.Correlation, start.Context.Cause,
                    Guid.ParseExact(operation[..32], "N"), decision.Digest)
                {
                    Origin = PlacementOrigin.From(start),
                    StartOccurrence = start.Context.Occurrence
                };
            }
            var id = Guid.NewGuid();
            run.ClaimId = id;
            run.Epoch = checked(run.Epoch + 1);
            run.LeaseUntilUtc = now.Add(worker.Lease);
            await db.SaveChangesAsync(token);
            return new Claim(runId, id, run.Epoch, row.Ordinal, decision.Digest, request);
        }, token);

    private async Task<(TimedInput Row, TimedTaskInput Input, TimedTaskDecision Decision)> EvaluateAsync(
        ReleaseCatalogDbContext db, TimedRun run, TimedTaskSnapshot state, CancellationToken token)
    {
        var row = await db.Set<TimedInput>().FindAsync([scope, run.RunId, run.SettledOrdinal + 1], token)
            ?? throw new ReleaseFailure("missing-task-input");
        var input = Read<TimedTaskInput>(row.Body);
        if (row.InputDigest != Hash(row.Body) || row.Disposition != null || row.InputKey != MessageKey(input) ||
            row.Timer != (input.Producer == null) || row.Timer != plan.Task.Timers.ContainsKey(input.Name))
        {
            throw new ReleaseFailure("corrupt-task-input");
        }
        if (row.Timer)
        {
            var wait = await db.Set<TimedWait>().FindAsync([scope, run.RunId, input.VisitId, input.Name], token);
            if (wait == null || wait.EnqueuedOrdinal != row.Ordinal || wait.DueUtc > row.AcceptedUtc ||
                wait.RuleDigest != plan.Task.Timers[input.Name].Digest ||
                wait.RetiredUtc != null && wait.VisitId == state.VisitId)
            {
                throw new ReleaseFailure("corrupt-timer");
            }
        }
        return (row, input, flow.Evaluate(state, input, row.AcceptedUtc));
    }

    private Task<bool> RenewAsync(Claim claim, CancellationToken token) =>
        registration.ExecuteGuardedAsync(async db =>
        {
            var (run, _, _) = await OpenRunAsync(db, claim.RunId, token);
            DemandClaim(run, claim);
            if (!await CanProcessAsync(db, run, token))
            {
                return false;
            }
            var until = (await NowAsync(db, token)).Add(worker.Lease);
            return await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE [workflow_publication].[TimedRuns]
                SET [LeaseUntilUtc]={until}
                WHERE [ScopeId]={scope} AND [RunId]={claim.RunId} AND [Epoch]={claim.Epoch} AND [ClaimId]={claim.Id}
                  AND [LeaseUntilUtc]>SYSUTCDATETIME() AND {until}>SYSUTCDATETIME()
                """, token) == 1;
        }, token);

    private static void DemandClaim(TimedRun run, Claim claim)
    {
        if (run.ClaimId != claim.Id || run.Epoch != claim.Epoch || run.SettledOrdinal + 1 != claim.Ordinal)
        {
            throw new ReleaseFailure("stale-claim");
        }
    }
}
