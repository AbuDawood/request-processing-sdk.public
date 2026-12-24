using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Controls;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Signals;

namespace RequestProcessing.Core.Workflow.SqlServer.Controls;

public sealed partial class SqlRunControls
{
    private sealed record Boundary(bool Closed, bool Busy, long Last, long Settled, string Visit);

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static Task<DateTimeOffset> NowAsync(ReleaseCatalogDbContext db, CancellationToken token) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);

    /// <summary>Reads the current grant fence under the caller's serializable transaction.</summary>
    /// <param name="db">Guarded catalog with the run or entry locked.</param>
    /// <param name="scope">Resolved installation scope.</param>
    /// <param name="runId">Public identity under that scope.</param>
    /// <param name="token">Cancels before a grant is committed.</param>
    /// <returns>The current fence, absent before the first intervention.</returns>
    internal static Task<RunControl?> GateAsync(ReleaseCatalogDbContext db, string scope, Guid runId, CancellationToken token) =>
        db.Set<RunControl>().SingleOrDefaultAsync(x => x.ScopeId == scope && x.RunId == runId, token);

    private async Task<Boundary?> CheckpointAsync(ReleaseCatalogDbContext db, Guid runId, CancellationToken token,
        bool? execution = null)
    {
        if (timed != null)
        {
            if (!await db.Set<TimedRun>().AnyAsync(x => x.ScopeId == scope && x.RunId == runId, token))
            {
                return null;
            }
            var proof = await timed.ControlCheckpointAsync(db, registration, worker, runId, token);
            return new(proof.Closed, proof.Busy, proof.Last, proof.Settled, proof.Visit);
        }

        // A reserved ordinal can have a staged native event even after expiry or explicit lease release.
        // Only settlement can close that possibility. Allow the original ordinal to recover meanwhile.
        var signals = new SqlSignalStore(registration);
        var work = await SqlSignalStore.LockAsync(db, scope, runId, token);
        var history = await signals.LoadAsync(db, worker.Scope, runId, work, execution ?? registration.Binding?.IsExecution ?? true, token);
        await SqlSignalStore.CheckWorkerAsync(db, worker, history, token);
        if (history.Entry == null || history.Start.Confirmation is not { } start)
        {
            return null;
        }
        var latest = work == null ? null : await SqlSignalStore.LatestAsync(db, work, history, token);
        var settled = work?.SettledOrdinal ?? 0;
        var outstanding = await db.Set<SignalFact>().AnyAsync(x => x.ScopeId == scope && x.RunId == runId &&
            x.Stage == "reserved" && x.Ordinal > settled, token);
        var now = await NowAsync(db, token);
        var leased = await db.Set<EntryWork>().AnyAsync(x => x.ScopeId == scope && x.RunId == runId && x.LeaseUntilUtc > now, token);
        return new(latest?.Completed == true, outstanding || leased || work?.ClaimId != null, work?.LastOrdinal ?? 0,
            settled, latest?.NextVisitId ?? start.VisitId);
    }

    private static ControlReceipt Receipt(ControlAudit fact, bool replayed = false) =>
        new(fact.CommandId, fact.Disposition, fact.Stage, fact.Revision, fact.HoldId, fact.Generation, fact.AtUtc)
        {
            Replayed = replayed
        };

    private static ControlGate Current(RunControl? gate) => gate == null
        ? new() : new(gate.Stage, gate.Revision, gate.Generation, gate.HoldId, gate.ThroughOrdinal);

    private static void Change(RunControl row, ControlGate gate, Guid command, DateTimeOffset at)
    {
        row.Stage = gate.Stage;
        row.CommandId = command;
        row.HoldId = gate.HoldId;
        row.Generation = gate.Generation;
        row.Revision = gate.Revision;
        row.ThroughOrdinal = gate.ThroughOrdinal;
        row.ChangedUtc = at;
    }

    private Task<ControlAudit?> LatestAsync(ReleaseCatalogDbContext db, Guid run, Guid command, CancellationToken token) =>
        db.Set<ControlAudit>().Where(x => x.ScopeId == scope && x.RunId == run && x.CommandId == command &&
            x.Phase != "rejected").OrderByDescending(x => x.Id).FirstOrDefaultAsync(token);

    private async Task<ControlReceipt> AppendAsync(ReleaseCatalogDbContext db, ControlCommand command, string actor,
        string intent, string phase, string disposition, string? correlation, ControlGate before, ControlGate after,
        Boundary? proof, DateTimeOffset now, CancellationToken token)
    {
        var audit = new ControlAudit
        {
            ScopeId = scope,
            RunId = command.RunId,
            CommandId = command.CommandId,
            Action = Enum.IsDefined(command.Action) ? command.Action.ToString() : "invalid",
            Actor = ControlCommand.Code(actor) ? actor : "unknown",
            Reason = ControlCommand.Code(command.Reason) ? command.Reason : "invalid",
            ExpectedRevision = command.ExpectedRevision,
            ExpectedHold = command.HoldId,
            ExpectedGeneration = command.Generation,
            Phase = phase,
            Disposition = disposition,
            Intent = intent,
            Configuration = worker.ConfigurationDigest,
            Correlation = correlation,
            PriorStage = before.Stage,
            Revision = after.Revision,
            Stage = after.Stage,
            Generation = after.Generation,
            HoldId = after.HoldId,
            OperationDigest = command.Operation == null ? null : Hash(command.Operation),
            JournalSequence = command.Sequence,
            Evidence = disposition == "reserved"
                ? db.ChangeTracker.Entries<EntryFact>().Single(x => x.State == EntityState.Added &&
                    x.Entity.RunId == command.RunId && x.Entity.Stage == "claimed").Entity.FactDigest
                : proof == null ? null : Hash(JsonSerializer.Serialize(proof)),
            AtUtc = now
        };
        db.Add(audit);
        await db.SaveChangesAsync(token);
        return Receipt(audit);
    }

    /// <summary>Returns one bounded page of protected decisions for a currently permitted run.</summary>
    /// <param name="runId">Public target in the current placement.</param>
    /// <param name="after">Last returned position, initially zero.</param>
    /// <param name="limit">Page size between one and one hundred.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Ordered decisions including refusals. The caller must hold audit permission.</returns>
    public Task<IReadOnlyList<ControlObservation>> AuditAsync(Guid runId, long after = 0, int limit = 50,
        CancellationToken cancellationToken = default) =>
        registration.ExecuteGuardedAsync<IReadOnlyList<ControlObservation>>(async db =>
        {
            if (after < 0 || limit is < 1 or > 100)
            {
                throw new ArgumentOutOfRangeException(after < 0 ? nameof(after) : nameof(limit));
            }
            var target = await DemandAsync(db, runId, ControlAction.Audit, cancellationToken);
            var rows = await db.Set<ControlAudit>().AsNoTracking().Where(x => x.ScopeId == scope && x.RunId == runId &&
                x.Id > after && x.Configuration == worker.ConfigurationDigest).OrderBy(x => x.Id).Take(limit)
                .ToArrayAsync(cancellationToken);
            Demand(target, ControlAction.Audit);
            return rows.Select(x => new ControlObservation(x.Id, x.Action, x.Actor, x.Reason, x.ExpectedRevision,
                x.PriorStage, Receipt(x), x.Correlation, x.OperationDigest, x.JournalSequence, x.Evidence)).ToArray();
        }, cancellationToken);
}
