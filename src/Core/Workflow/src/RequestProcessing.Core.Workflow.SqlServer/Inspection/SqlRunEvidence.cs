using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Inspection;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Signals;
using RequestProcessing.Core.Workflow.SqlServer.Dispatch;
using RequestProcessing.Core.Workflow.SqlServer.Entries;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Signals;
using Inbox = RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.SignalInput;

namespace RequestProcessing.Core.Workflow.SqlServer.Inspection;

/// <summary>Combines linked provider evidence for one authorized run without loading business content.</summary>
/// <param name="db">Stable inspection transaction.</param>
/// <param name="scope">Authorized catalog address.</param>
/// <param name="run">Original admission identity.</param>
/// <param name="accepted">Admission time.</param>
internal sealed class SqlRunEvidence(ReleaseCatalogDbContext db, string scope, Guid run, DateTimeOffset accepted)
{
    private const int Limit = 128;
    private readonly List<RunObservation> observations = [];
    private readonly List<(SignalFact Fact, SignalCheckpoint Checkpoint)> applied = [];
    private readonly List<(long Ordinal, byte[] Operation, string Digest, DateTimeOffset At)> receipts = [];
    private int transitions;
    private bool gap;
    private long expected;
    private DateTimeOffset? latest;
    private DateTimeOffset? signalThrough;

    /// <summary>Gets the recoverable prefix of verified progress.</summary>
    internal IReadOnlyList<RunObservation> Observations => observations.AsReadOnly();

    /// <summary>Includes an outstanding tail when the evidence cannot prove a complete prefix.</summary>
    internal long HighWater => Math.Max(expected, observations.Count + (gap ? 1 : 0));

    /// <summary>Gets the number of pending outgoing obligations on this run.</summary>
    internal long Backlog
    {
        get; private set;
    }

    /// <summary>Gets the oldest undelivered event time, independent of waiting age.</summary>
    internal DateTimeOffset? OldestReadyUtc
    {
        get; private set;
    }

    /// <summary>Gets the latest recorded milestone or operation decision.</summary>
    internal DateTimeOffset LatestUtc => latest ?? accepted;

    private void RecordSource(long count, DateTimeOffset at)
    {
        expected += count;
        if (at > LatestUtc)
        {
            latest = at;
        }
    }

    /// <summary>Restores the original dispatch, attempt order, signal transitions and event coverage.</summary>
    /// <param name="startDigest">Original trusted start context digest.</param>
    /// <param name="configuration">Pinned activation digest.</param>
    /// <param name="release">Historical release family and version.</param>
    /// <param name="policy">Trusted binding lookup for the installed policy.</param>
    /// <param name="grant">Current inspection scope.</param>
    /// <param name="ct">Cancels a pending snapshot.</param>
    /// <returns>Completion when the retained facts have been checked.</returns>
    internal async Task LoadAsync(string startDigest, string configuration, ReleaseKey release,
        Func<ReleaseKey, string, EntryPolicy?> policy, InspectionGrant grant, CancellationToken ct)
    {
        try
        {
            var starts = await db.Set<StartDispatchFact>().AsNoTracking()
                .Where(x => x.ScopeId == scope && x.RunId == run).Take(2).ToListAsync(ct);
            var authorized = starts.SingleOrDefault(x => x.Stage == "authorized");
            var confirmed = starts.SingleOrDefault(x => x.Stage == "confirmed");
            if (authorized != null)
            {
                Check(authorized.FactDigest == StartEvidence.Seal(startDigest, authorized));
            }
            if (confirmed != null)
            {
                RecordSource(1, confirmed.AtUtc);
                Check(authorized != null && confirmed.Reference == authorized.Reference && confirmed.Epoch >= authorized.Epoch &&
                    confirmed.AtUtc >= authorized.AtUtc && confirmed.FactDigest == StartEvidence.Seal(authorized.FactDigest, confirmed));
                Add("start", confirmed.AtUtc, confirmed.VisitId!, 1, confirmed.State!, [Wait(1)]);
                try
                {
                    await SignalsAsync(confirmed, ct);
                    signalThrough = null;
                }
                catch (Exception error) when (error is ReleaseFailure or JsonException)
                {
                    // Retain the independently proved prefix, including attempts through the last good reservation.
                    gap = true;
                }
                await AttemptsAsync(configuration, release, policy, grant, ct);
                Advance(DateTimeOffset.MaxValue);
            }
            await CoverageAsync(grant, confirmed, ct);
        }
        catch (Exception error) when (error is ReleaseFailure or JsonException)
        {
            // Missing proof is a coverage gap, never an inferred outcome.
            gap = true;
        }
    }

    private async Task SignalsAsync(StartDispatchFact start, CancellationToken ct)
    {
        var work = await db.Set<SignalWork>().Where(x => x.ScopeId == scope && x.RunId == run)
            .Select(x => new { x.SettledOrdinal, x.LastOrdinal }).SingleOrDefaultAsync(ct);
        if (work == null)
        {
            return;
        }
        signalThrough = start.AtUtc;
        Check(work.SettledOrdinal <= work.LastOrdinal);
        var inputs = await db.Set<Inbox>().Where(x => x.ScopeId == scope && x.RunId == run)
            .OrderBy(x => x.Ordinal).Take(Limit + 1)
            .Select(x => new { x.Ordinal, x.EvidenceDigest, x.InputDigest, x.Operation, x.AcceptedUtc }).ToListAsync(ct);
        var facts = await db.Set<SignalFact>().AsNoTracking().Where(x => x.ScopeId == scope && x.RunId == run)
            .OrderBy(x => x.Ordinal).Take(Limit * 2 + 1).ToListAsync(ct);
        foreach (var milestone in facts.Where(x => x.Disposition == "applied"))
        {
            RecordSource(1, milestone.AtUtc);
        }
        var visit = start.VisitId!;
        var node = start.State!;
        var entered = start.AtUtc;
        foreach (var input in inputs)
        {
            Check(input.Ordinal == receipts.Count + 1 && input.Ordinal <= work.LastOrdinal && input.Ordinal <= Limit);
            if (input.AcceptedUtc > signalThrough)
            {
                signalThrough = input.AcceptedUtc;
            }
            receipts.Add((input.Ordinal, input.Operation, input.InputDigest, input.AcceptedUtc));
            var reserved = facts.SingleOrDefault(x => x.Ordinal == input.Ordinal && x.Stage == "reserved");
            var settled = facts.SingleOrDefault(x => x.Ordinal == input.Ordinal && x.Stage == "settled");
            if (reserved != null)
            {
                SqlSignalStore.CheckFact(reserved, input.EvidenceDigest, visit, node);
                Check(reserved.AtUtc >= entered && reserved.AtUtc >= input.AcceptedUtc);
                signalThrough = reserved.AtUtc;
            }
            Check((settled != null) == (input.Ordinal <= work.SettledOrdinal));
            if (settled == null)
            {
                continue;
            }
            SqlSignalStore.CheckFact(settled, input.EvidenceDigest, visit, node);
            if (settled.Disposition != "applied")
            {
                signalThrough = settled.AtUtc;
                continue;
            }
            Check(reserved != null && settled.AtUtc >= reserved.AtUtc && settled.Checkpoint != null &&
                !applied.Any(a => a.Checkpoint.Completed));
            var next = JsonSerializer.Deserialize<SignalCheckpoint>(settled.Checkpoint!) ?? throw Incomplete();
            Check(next.Reference == start.Reference && next.Ordinal == input.Ordinal && next.VisitId == visit &&
                next.InputDigest == input.InputDigest && !string.IsNullOrEmpty(next.NextVisitId) &&
                next.NextVisitId != start.VisitId && !applied.Any(a => a.Checkpoint.NextVisitId == next.NextVisitId) &&
                !string.IsNullOrEmpty(next.NextState));
            applied.Add((settled, next));
            visit = next.NextVisitId;
            node = next.NextState;
            entered = settled.AtUtc;
            signalThrough = entered;
        }
        Check(inputs.Count == work.LastOrdinal && facts.All(x => x.Ordinal >= 1 && x.Ordinal <= work.LastOrdinal));
    }

    private async Task AttemptsAsync(string configuration, ReleaseKey release,
        Func<ReleaseKey, string, EntryPolicy?> policy, InspectionGrant grant, CancellationToken ct)
    {
        var work = await db.Set<EntryWork>().Where(x => x.ScopeId == scope && x.RunId == run)
            .Select(x => new
            {
                x.GroupId,
                x.Generation,
                x.ConfigurationDigest,
                x.RegisteredUtc,
                x.Operation,
                x.BindingDigest,
                x.EvidenceDigest,
                x.Epoch
            }).SingleOrDefaultAsync(ct);
        if (work == null)
        {
            return;
        }
        Check(work.GroupId == grant.Placement.GroupId && work.Generation == grant.Placement.Generation &&
            work.ConfigurationDigest == configuration);
        // Read the independent tail before projecting. A missing reader must not conceal lag.
        RecordSource(1, work.RegisteredUtc);
        var journal = db.Set<EntryAttemptFact>().AsNoTracking().Where(x => x.ScopeId == scope && x.RunId == run);
        var head = await journal.OrderByDescending(x => x.Sequence)
            .Select(x => new { x.Sequence, x.AtUtc }).FirstOrDefaultAsync(ct);
        if (head != null)
        {
            RecordSource(head.Sequence, head.AtUtc);
        }
        if (work.RegisteredUtc > signalThrough)
        {
            return;
        }
        var limits = policy(release, work.BindingDigest) ?? throw Incomplete();
        var operation = work.Operation;
        var origin = observations[0];
        Add("intent", work.RegisteredUtc, origin.VisitId, 1, origin.Node,
            [new("entry", "queued", OperationId: operation)]);
        var rows = await journal.OrderBy(x => x.Sequence).Take(Limit + 1).ToListAsync(ct);
        var bytes = Encoding.UTF8.GetBytes(operation);
        var receipt = receipts.SingleOrDefault(x => x.Operation.Length == bytes.Length + 1 &&
            x.Operation[0] == bytes.Length && x.Operation.AsSpan(1).SequenceEqual(bytes));
        var resolved = false;
        var attempt = 0;
        var probes = 0;
        var attemptId = Guid.Empty;
        EntryAttemptFact? prior = null;
        IssueEvidence? open = null;
        foreach (var row in rows)
        {
            if (row.AtUtc > signalThrough)
            {
                return;
            }
            Check(row.Sequence == (prior?.Sequence ?? 0) + 1 && row.Sequence <= Limit && row.Epoch <= work.Epoch &&
                row.AtUtc >= (prior?.AtUtc ?? work.RegisteredUtc) &&
                SqlEntryStore.Verified(work.EvidenceDigest, row, prior?.FactDigest));
            if (row.Stage == "reserved")
            {
                Check(!resolved && probes == 0 && ++attempt == row.Attempt &&
                    SqlEntryStore.ValidReservation(limits, row, prior, rows[0].AtUtc));
                attemptId = row.AttemptId;
            }
            if (row.Stage == "probe")
            {
                Check(!resolved && ++probes <= limits.ProbeLimit);
            }
            Check(attempt > 0 && row.Attempt == attempt && row.AttemptId == attemptId && row.Probe == probes);
            if (row.Stage == "resolved")
            {
                Check(!resolved && receipt.Ordinal > 0 && receipt.At == row.AtUtc && receipt.Digest == row.EvidenceDigest);
                resolved = true;
            }
            if (row.Stage == "conflict")
            {
                Check(resolved && receipt.Digest != row.EvidenceDigest);
            }
            Advance(row.AtUtc);
            var current = observations[^1];
            Check(!current.Terminal || row.Stage == "conflict");
            var evidence = new AttemptEvidence(operation, row.AttemptId.ToString("N"), row.Attempt, limits.SendLimit,
                FormattableString.Invariant($"{limits.Id}@{limits.Version}"), row.Stage, row.Code, row.Probe, row.DueUtc,
                row.Stage == "resolved" ? $"receipt-{receipt.Ordinal}" : null, origin.VisitId);
            var issue = Incident(row, operation, origin.VisitId, ref open);
            var obligations = row.Stage == "conflict" ? current.Obligations :
                State(row, operation, open?.Code == "decision.uncertain");
            Add($"attempt-{row.Sequence}", row.AtUtc, current.VisitId, current.Visit, current.Node, obligations,
                current.Terminal, evidence, issue);
            prior = row;
        }
        Check(prior?.Sequence == head?.Sequence && resolved == (receipt.Ordinal > 0));
    }

    private static IssueEvidence? Incident(EntryAttemptFact row, string operation, string origin, ref IssueEvidence? open)
    {
        if (row.Stage == "conflict")
        {
            return new("dispute", "result.conflict", operation, OriginVisitId: origin);
        }
        if (row.Stage == "resolved" && open != null)
        {
            var resolution = open with
            {
                Resolution = "owner-receipt"
            };
            open = null;
            return resolution;
        }
        var code = row.Code switch
        {
            "retry-scheduled" => "delivery.transient",
            "unresolved-probe" or "unknown-effect" => "decision.uncertain",
            "attempt-exhausted" or "window-exhausted" or "permanent" or "policy-denied" => "operation.exhausted",
            _ => null
        };
        return code == null ? null : open = new(open?.Id ?? $"incident-{row.Sequence}", code, operation, OriginVisitId: origin);
    }

    private static RunObligation[] State(EntryAttemptFact row, string operation, bool uncertain)
    {
        var status = row.Code switch
        {
            "retry-scheduled" => "retrying",
            "unresolved-probe" or "unknown-effect" => "blocked",
            "attempt-exhausted" or "window-exhausted" or "permanent" or "policy-denied" => "failed",
            "owner-receipt" => "queued",
            "receipt-query" => uncertain ? "blocked" : "running",
            "manual-read" => "running",
            _ => "awaiting"
        };
        return [new("entry", status, status == "awaiting" ? "operation" : null, row.DueUtc, operation)];
    }

    private void Advance(DateTimeOffset before)
    {
        while (transitions < applied.Count && applied[transitions].Fact.AtUtc < before)
        {
            var (fact, checkpoint) = applied[transitions++];
            var visit = transitions + 1;
            Add($"signal-{fact.Ordinal}", fact.AtUtc, checkpoint.NextVisitId, visit, checkpoint.NextState,
                checkpoint.Completed ? [] : [Wait(visit)], checkpoint.Completed, exit: "signal");
        }
    }

    private static RunObligation Wait(int ordinal) => new($"signal-{ordinal}", "awaiting", "signal");

    private void Add(string id, DateTimeOffset at, string visit, int index, string node,
        IReadOnlyList<RunObligation> obligations, bool terminal = false, AttemptEvidence? attempt = null,
        IssueEvidence? issue = null, string? exit = null)
    {
        var sequence = observations.Count + 1;
        observations.Add(new($"{run:N}.{id}", sequence, index, at, visit, index, node, obligations, terminal,
            Attempt: attempt, Issue: issue, ExitReason: exit));
    }

    private async Task CoverageAsync(InspectionGrant grant, StartDispatchFact? confirmed, CancellationToken ct)
    {
        var events = await db.Set<EventPublication>().Where(x => x.ScopeId == scope && x.RunId == run)
            .Select(x => new { x.Source, x.EventId, x.Type, x.AtUtc, x.Tenant, x.GroupId, x.PlacementGeneration })
            .Take(4).ToListAsync(ct);
        if (events.Count == 0)
        {
            return;
        }
        foreach (var fact in events)
        {
            Check(fact.Tenant == grant.Tenant && fact.GroupId == grant.Placement.GroupId &&
                fact.PlacementGeneration == grant.Placement.Generation);
            RecordSource(0, fact.AtUtc);
        }
        var completed = observations.FirstOrDefault(x => x.Terminal);
        Check(events.Count == 1 + (confirmed == null ? 0 : 1) + (completed == null ? 0 : 1) &&
            events.Select(x => x.Source).Distinct().Count() == 1);
        foreach (var fact in events)
        {
            var time = fact.Type switch
            {
                "workflow.run-admitted.v1" => accepted,
                "workflow.run-started.v1" => confirmed?.AtUtc,
                "workflow.run-completed.v1" => completed?.AtUtc,
                _ => null
            };
            Check(time == fact.AtUtc);
            var pending = await db.Set<EventDelivery>().LongCountAsync(x => x.Source == fact.Source &&
                x.EventId == fact.EventId && x.StagedUtc == null, ct);
            Backlog += pending;
            if (pending > 0 && (OldestReadyUtc == null || fact.AtUtc < OldestReadyUtc))
            {
                OldestReadyUtc = fact.AtUtc;
            }
        }
    }

    private static ReleaseFailure Incomplete() => new("incomplete-inspection");

    private static void Check(bool condition)
    {
        if (!condition)
        {
            throw Incomplete();
        }
    }
}
