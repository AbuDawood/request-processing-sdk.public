using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Dispatch;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Signals;
using History = RequestProcessing.Core.Workflow.SqlServer.Signals.SqlSignalStore.History;

namespace RequestProcessing.Core.Workflow.SqlServer.Entries;

/// <summary>Reconstructs one protected operation budget across claims and authenticated results.</summary>
internal sealed partial class SqlEntryStore
{
    private sealed record Journal(List<EntryAttemptFact> Rows, EntryAuthorization? Authorization,
        int Probes, SignalReceipt? Receipt);

    /// <summary>Returns only verified facts for this worker's original operation under current response authority.</summary>
    /// <param name="worker">Original deployment and placement.</param>
    /// <param name="runId">Admitted run owning the operation.</param>
    /// <param name="grant">Current grant for the protected owner and producer.</param>
    /// <param name="cancellationToken">Cancels the scoped read.</param>
    /// <returns>Ordered observations with canonical digests in place of owner payloads.</returns>
    public Task<IReadOnlyList<EntryAttempt>> HistoryAsync(StartWorker worker, Guid runId, AdmissionAccess grant,
        CancellationToken cancellationToken = default) => registration.ExecuteGuardedAsync<IReadOnlyList<EntryAttempt>>(async db =>
    {
        var (work, history, intent) = await LoadAsync(db, worker, runId, cancellationToken);
        await CheckGrantAsync(db, history, intent, grant, cancellationToken);
        var journal = await ReadJournalAsync(db, work, history, intent.Wait, cancellationToken);
        return journal.Rows.Select(Project).ToArray();
    }, cancellationToken);

    /// <summary>Commits a proven failure and relinquishes the current lease in the same guarded transaction.</summary>
    /// <param name="worker">Original deployment and placement.</param>
    /// <param name="claim">Issued direct invocation with current ownership.</param>
    /// <param name="grant">Live authorization for the exact entry.</param>
    /// <param name="failure">Scoped evidence from the installed wrapper.</param>
    /// <param name="cancellationToken">Cancels before the decision commits.</param>
    /// <returns>The final stop reason or the single persisted retry instant.</returns>
    public Task<EntryDecision> FailAsync(StartWorker worker, EntryClaim claim, AdmissionAccess grant, EntryFailure failure,
        CancellationToken cancellationToken = default) => registration.ExecuteGuardedAsync(async db =>
    {
        var token = cancellationToken;
        var (work, history, intent) = await LoadAsync(db, worker, claim.Intent.RunId, token);
        await CheckGrantAsync(db, history, intent, grant, token);
        var journal = await ReadJournalAsync(db, work, history, intent.Wait, token);
        var now = await NowAsync(db, token);
        if (history.Entry!.IsCommand || journal.Authorization is not { } issued || journal.Receipt != null ||
            journal.Rows[^1].Stage != "reserved" || journal.Probes != 0 || failure == null ||
            failure.AttemptId != issued.AttemptId || claim.ClaimId != issued.AttemptId ||
            claim.Intent.Wait != intent.Wait || claim.IssuedUtc != issued.AtUtc || claim.Authorization != issued ||
            claim.Probes != 0 || claim.Receipt != null || claim.RetryDue || claim.ClaimId != work.ClaimId ||
            claim.Generation != work.Epoch || claim.ExpiresUtc != work.LeaseUntilUtc || claim.ExpiresUtc <= now)
        {
            throw new ReleaseFailure("stale-claim");
        }
        var policy = history.Entry.Descriptor.Limits;
        var jitter = (int)Random.Shared.NextInt64((long)(policy.Retry?.JitterSeconds ?? 0) + 1);
        var decision = EntryRetry.Decide(policy, issued, now, failure.Transient, failure.RetryAfterUtc, jitter);
        Append(db, work, journal.Rows, work.Epoch, new(journal.Rows.Count + 1, issued.AttemptNumber, issued.AttemptId,
            0, "decision", decision.Code, now, decision.DueUtc, null));
        await db.SaveChangesAsync(token);
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE [workflow_publication].[EntryWork]
            SET [ClaimId]=NULL, [LeaseUntilUtc]=NULL, [WakeUtc]={decision.DueUtc}
            WHERE [ScopeId]={work.ScopeId} AND [RunId]={work.RunId} AND [Epoch]={claim.Generation}
              AND [ClaimId]={claim.ClaimId} AND [LeaseUntilUtc]={claim.ExpiresUtc} AND [LeaseUntilUtc]>SYSUTCDATETIME()
            """, token);
        if (changed != 1)
        {
            throw new ReleaseFailure("stale-claim");
        }
        return decision;
    }, cancellationToken);

    /// <summary>Links an authenticated winner or contradictory digest to its original invocation inside signal ingress.</summary>
    /// <param name="db">Serial transaction holding the protected wait.</param>
    /// <param name="history">Verified historical installation and admission.</param>
    /// <param name="wait">Original owner and operation association.</param>
    /// <param name="digest">Canonical digest computed from the authenticated result.</param>
    /// <param name="at">Catalog acceptance or conflict time, in UTC.</param>
    /// <param name="conflict">True only for a verified contradiction to the stored result.</param>
    /// <param name="token">Cancels before ingress commit.</param>
    /// <returns>Completion after adding any new fact to the caller's transaction.</returns>
    internal static async Task RecordResultAsync(ReleaseCatalogDbContext db, History history, SignalWaitSpec wait,
        string digest, DateTimeOffset at, bool conflict, CancellationToken token)
    {
        var scope = Releases.SqlReleaseStore.Address(wait.Scope);
        // CheckResultAsync locked the entry before reading the clock or accepting a winning input.
        var work = await db.Set<EntryWork>().FindAsync([scope, wait.Target.Run], token)
            ?? throw new ReleaseFailure("missing-entry");
        var journal = await ReadJournalAsync(db, work, history, wait, token);
        var issued = journal.Authorization ?? throw new ReleaseFailure("admission-forbidden");
        if (conflict != (journal.Receipt != null))
        {
            throw new ReleaseFailure("corrupt-entry");
        }
        if (conflict && journal.Rows.Any(row => row.Stage == "conflict" && row.EvidenceDigest == digest))
        {
            return;
        }
        Append(db, work, journal.Rows, work.Epoch, new(journal.Rows.Count + 1, issued.AttemptNumber, issued.AttemptId,
            journal.Probes, conflict ? "conflict" : "resolved", conflict ? "result-conflict" : "owner-receipt",
            at, null, digest));
        if (work.ClaimId == null)
        {
            work.WakeUtc = null;
        }
    }

    private static EntryAttempt Project(EntryAttemptFact row) => new(row.Sequence, row.Attempt, row.AttemptId,
        row.Probe, row.Stage, row.Code, row.AtUtc, row.DueUtc, row.EvidenceDigest);

    /// <summary>Checks a journal link without loading arguments, owner keys or the execution grant.</summary>
    /// <param name="workDigest">Original operation evidence.</param>
    /// <param name="row">Observed immutable journal row.</param>
    /// <param name="previous">Digest of the preceding row, absent for the first reservation.</param>
    /// <returns>True only for the exact scoped attempt and its predecessor.</returns>
    internal static bool Verified(string workDigest, EntryAttemptFact row, string? previous) =>
        row.FactDigest == Seal(workDigest, row.Epoch, Project(row), previous);

    private static string Seal(string workDigest, long epoch, EntryAttempt fact, string? previous) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "entry-attempt/1",
            EvidenceDigest = workDigest,
            previous,
            epoch,
            fact.Sequence,
            fact.AttemptNumber,
            fact.AttemptId,
            fact.Probe,
            fact.Stage,
            fact.Code,
            fact.AtUtc,
            fact.DueUtc,
            evidence = fact.EvidenceDigest
        })));

    private static void Append(ReleaseCatalogDbContext db, EntryWork work, List<EntryAttemptFact> rows,
        long epoch, EntryAttempt fact)
    {
        var row = new EntryAttemptFact
        {
            ScopeId = work.ScopeId,
            RunId = work.RunId,
            Sequence = fact.Sequence,
            Epoch = epoch,
            Attempt = fact.AttemptNumber,
            AttemptId = fact.AttemptId,
            Probe = fact.Probe,
            Stage = fact.Stage,
            Code = fact.Code,
            AtUtc = fact.AtUtc,
            DueUtc = fact.DueUtc,
            EvidenceDigest = fact.EvidenceDigest,
            FactDigest = Seal(work.EvidenceDigest, epoch, fact, rows.LastOrDefault()?.FactDigest)
        };
        rows.Add(row);
        db.Add(row);
    }

    private static async Task<Journal> ReadJournalAsync(ReleaseCatalogDbContext db, EntryWork work,
        History history, SignalWaitSpec wait, CancellationToken token)
    {
        var first = await EntryEvidence.AuthorizationAsync(db, work, history, token);
        var (receipt, digest) = await SqlSignalStore.EntryReceiptAsync(db, history, wait, token);
        var rows = await db.Set<EntryAttemptFact>().Where(x => x.ScopeId == work.ScopeId && x.RunId == work.RunId)
            .OrderBy(x => x.Sequence).ToListAsync(token);
        var proofs = await db.Set<EntryFact>().Where(x => x.ScopeId == work.ScopeId && x.RunId == work.RunId &&
            (x.Stage == "authorized" || x.Stage == "probe")).OrderBy(x => x.Sequence).ToArrayAsync(token);
        if (first == null)
        {
            return rows.Count == 0 && receipt == null && proofs.Length == 0
                ? new(rows, null, 0, null) : throw new ReleaseFailure("corrupt-entry");
        }
        var policy = history.Entry!.Descriptor.Limits;
        if (proofs.Length == 0 || proofs[0].Stage != "authorized" || proofs.Length - 1 > policy.ProbeLimit)
        {
            throw new ReleaseFailure("corrupt-entry");
        }
        foreach (var proof in proofs)
        {
            EntryEvidence.Check(work, proof);
        }

        // Earlier installations have only authorization, probe and protected signal evidence.
        // Reconstruct their prefix in memory. Only a subsequent guarded write persists it.
        if (rows.Count == 0 && policy.SendLimit == 1)
        {
            foreach (var proof in proofs)
            {
                var send = proof.Stage == "authorized";
                Append(db, work, rows, proof.Epoch, new(rows.Count + 1, 1, first.AttemptId, proof.Sequence,
                    send ? "reserved" : "probe", send ? "initial" : "receipt-query", proof.AtUtc, null, null));
            }
            if (receipt != null)
            {
                Append(db, work, rows, work.Epoch, new(rows.Count + 1, 1, first.AttemptId, proofs.Length - 1,
                    "resolved", "owner-receipt", receipt.AcceptedUtc, null, digest));
            }
        }

        var epochs = rows.Where(r => r.Stage == "probe" || r.Stage == "reserved" && r.Attempt > 1)
            .Select(r => r.Epoch).Distinct().ToArray();
        var owners = epochs.Length == 0 ? new Dictionary<long, EntryFact>() :
            await db.Set<EntryFact>().Where(f => f.ScopeId == work.ScopeId && f.RunId == work.RunId &&
                f.Stage == "claimed" && epochs.Contains(f.Epoch)).ToDictionaryAsync(f => f.Epoch, token);
        var current = first;
        var attempt = 0;
        var probes = 0;
        string? accepted = null;
        EntryAttemptFact? previous = null;
        foreach (var row in rows)
        {
            if (row.Sequence != (previous?.Sequence ?? 0) + 1 || row.Epoch > work.Epoch ||
                row.AtUtc < (previous?.AtUtc ?? work.RegisteredUtc) ||
                !Verified(work.EvidenceDigest, row, previous?.FactDigest))
            {
                throw new ReleaseFailure("corrupt-entry");
            }
            if (row.Stage == "reserved")
            {
                if (++attempt != row.Attempt || probes != 0 || accepted != null ||
                    !ValidReservation(policy, row, previous, first.AtUtc) ||
                    attempt == 1 && (row.AttemptId != first.AttemptId || row.AtUtc != first.AtUtc || row.Epoch != proofs[0].Epoch))
                {
                    throw new ReleaseFailure("corrupt-entry");
                }
                if (attempt > 1)
                {
                    CheckIssuer(row, row.AttemptId);
                    current = new(row.AttemptId, row.AtUtc, first.DeadlineUtc, attempt, first.AtUtc);
                }
            }
            if (row.Stage == "probe")
            {
                if (++probes >= proofs.Length || proofs[probes].Sequence != probes ||
                    proofs[probes].AtUtc != row.AtUtc || proofs[probes].Epoch != row.Epoch)
                {
                    throw new ReleaseFailure("corrupt-entry");
                }
                CheckIssuer(row, proofs[probes].ClaimId);
            }
            if (row.Stage == "resolved")
            {
                accepted = row.EvidenceDigest;
            }
            if (row.Attempt != attempt || row.AttemptId != current.AttemptId || row.Probe != probes ||
                row.Stage == "conflict" && accepted == null)
            {
                throw new ReleaseFailure("corrupt-entry");
            }
            previous = row;
        }
        if (attempt == 0 || probes != proofs.Length - 1 || accepted != digest)
        {
            throw new ReleaseFailure("corrupt-entry");
        }
        return new(rows, current, probes, receipt);

        void CheckIssuer(EntryAttemptFact row, Guid claim)
        {
            if (!owners.TryGetValue(row.Epoch, out var owner) || owner.ClaimId != claim || owner.AtUtc > row.AtUtc)
            {
                throw new ReleaseFailure("corrupt-entry");
            }
            EntryEvidence.Check(work, owner);
        }
    }
}
