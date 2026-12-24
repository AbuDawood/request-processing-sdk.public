using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Dispatch;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;
using RequestProcessing.Core.Workflow.SqlServer.Signals;
using SignalCheckpoint = RequestProcessing.Core.Workflow.Signals.SignalCheckpoint;

namespace RequestProcessing.Core.Workflow.SqlServer.Releases;

/// <summary>Checks original admission and settlement evidence under the archive transaction.</summary>
internal static class ArchiveChecks
{
    /// <summary>Refuses archive while a local run or delivery remains unconfirmed or unresolved.</summary>
    /// <param name="db">Serializable transaction shared with the lifecycle write.</param>
    /// <param name="owner">Original catalog address.</param>
    /// <param name="release">Retained release, independent of current deployment settings.</param>
    /// <param name="ct">Cancels pending reads.</param>
    /// <returns>Completion after checking local obligations. External coverage is still required.</returns>
    internal static async Task DemandDrainedAsync(ReleaseCatalogDbContext db, string owner, ReleaseArtifact release,
        CancellationToken ct)
    {
        // Admissions reference the immutable route generation, even after its head has moved.
        var admissions =
            from run in db.Set<PurposeAdmission>()
            join selection in db.Set<SelectionChange>()
                on new
                {
                    run.ScopeId,
                    run.RouteId,
                    Generation = run.Activation
                }
                equals new
                {
                    selection.ScopeId,
                    selection.RouteId,
                    selection.Generation
                }
            where run.ScopeId == owner && selection.ReleaseId == release.Key.Id && selection.ReleaseVersion == release.Key.Version
            orderby run.RunId
            select new
            {
                run.RunId,
                run.GroupId,
                run.Generation,
                run.ConfigurationDigest,
                Expected = selection.ConfigurationDigest
            };

        const int batch = 64;
        for (var offset = 0; ; offset = checked(offset + batch))
        {
            var page = await admissions.Skip(offset).Take(batch).ToArrayAsync(ct);
            foreach (var run in page)
            {
                if (run.ConfigurationDigest != run.Expected || await db.Set<RunControl>().AnyAsync(
                    x => x.ScopeId == owner && x.RunId == run.RunId && x.Stage != "enabled", ct))
                {
                    throw Blocked();
                }
                var start = await ConfirmedAsync(db, owner, run.RunId, ct);
                if (release.Reader == 3)
                {
                    await TimedAsync(db, start, release.Digest, run.GroupId, run.Generation, run.ConfigurationDigest, ct);
                }
                else if (release.Reader is 1 or 2)
                {
                    await SignalsAsync(db, start, run.GroupId, run.Generation, run.ConfigurationDigest, release.Reader == 2, ct);
                }
                else
                {
                    throw Blocked();
                }

                var pending =
                    from publication in db.Set<EventPublication>()
                    join delivery in db.Set<EventDelivery>()
                        on new
                        {
                            publication.Source,
                            publication.EventId
                        } equals new
                        {
                            delivery.Source,
                            delivery.EventId
                        }
                    where publication.ScopeId == owner && publication.RunId == run.RunId && delivery.StagedUtc == null
                    select delivery.DeliveryId;
                if (await pending.AnyAsync(ct))
                {
                    throw Blocked();
                }
            }
            if (page.Length < batch)
            {
                return;
            }
        }
    }

    private static ReleaseFailure Blocked() => new("archive-blocked");

    private static async Task<StartDispatchFact> ConfirmedAsync(ReleaseCatalogDbContext db, string owner, Guid run,
        CancellationToken ct)
    {
        var dispatch = await db.Set<StartDispatch>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.ScopeId == owner && x.RunId == run, ct);
        var facts = await db.Set<StartDispatchFact>().AsNoTracking()
            .Where(x => x.ScopeId == owner && x.RunId == run).ToListAsync(ct);
        var sent = facts.SingleOrDefault(x => x.Stage == "authorized");
        var confirmed = facts.SingleOrDefault(x => x.Stage == "confirmed");
        if (dispatch == null || dispatch.ClaimId != null || dispatch.LeaseUntilUtc != null ||
            sent == null || confirmed == null || confirmed.Reference != sent.Reference ||
            confirmed.Epoch != dispatch.Epoch || confirmed.Epoch < sent.Epoch || confirmed.AtUtc < sent.AtUtc ||
            sent.FactDigest != StartEvidence.Seal(dispatch.EvidenceDigest, sent) ||
            confirmed.FactDigest != StartEvidence.Seal(sent.FactDigest, confirmed))
        {
            throw Blocked();
        }
        return confirmed;
    }

    private static T Read<T>(byte[] bytes) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes) ?? throw Blocked();
        }
        catch (JsonException)
        {
            throw Blocked();
        }
    }

    private static async Task TimedAsync(ReleaseCatalogDbContext db, StartDispatchFact start, string plan,
        string group, long generation, string configuration, CancellationToken ct)
    {
        var owner = start.ScopeId;
        var run = start.RunId;
        var timed = await db.Set<TimedRun>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.ScopeId == owner && x.RunId == run, ct);
        if (timed == null || timed.GroupId != group || timed.Generation != generation || timed.ConfigurationDigest != configuration ||
            timed.ClaimId != null || timed.LeaseUntilUtc != null || timed.LastOrdinal == 0 || timed.LastOrdinal != timed.SettledOrdinal ||
            timed.SnapshotDigest != Convert.ToHexStringLower(SHA256.HashData(timed.Snapshot)))
        {
            throw Blocked();
        }
        var state = Read<TimedTaskSnapshot>(timed.Snapshot);
        var inputs = db.Set<TimedInput>().Where(x => x.ScopeId == owner && x.RunId == run);
        if (state.RunId != run || state.Reference != start.Reference || state.PlanDigest != plan || !state.Closed || state.Blocked ||
            state.Pending != null || state.Reservation != null || state.Timers.IsDefault || !state.Timers.IsEmpty ||
            await inputs.LongCountAsync(ct) != timed.LastOrdinal ||
            await inputs.AnyAsync(x => x.Disposition == null || x.Evidence == null || x.Ordinal > timed.LastOrdinal, ct) ||
            await db.Set<TimedWait>().AnyAsync(x => x.ScopeId == owner && x.RunId == run && x.RetiredUtc == null, ct))
        {
            throw Blocked();
        }
    }

    private static async Task SignalsAsync(ReleaseCatalogDbContext db, StartDispatchFact start, string group,
        long generation, string configuration, bool expectsEntry, CancellationToken ct)
    {
        var owner = start.ScopeId;
        var run = start.RunId;
        var work = await db.Set<SignalWork>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.ScopeId == owner && x.RunId == run, ct);
        if (work == null || work.GroupId != group || work.Generation != generation || work.ConfigurationDigest != configuration ||
            work.ClaimId != null || work.LeaseUntilUtc != null || work.WakeUtc != null || work.LastOrdinal != work.SettledOrdinal)
        {
            throw Blocked();
        }
        // A restored cursor can lag an accepted input even when all earlier ordinals are settled.
        var inputs = db.Set<SignalInput>().AsNoTracking().Where(x => x.ScopeId == owner && x.RunId == run);
        var facts = db.Set<SignalFact>().AsNoTracking().Where(x => x.ScopeId == owner && x.RunId == run);
        var applied = await facts.Where(x => x.Stage == "settled" && x.Disposition == "applied")
            .OrderByDescending(x => x.Ordinal).FirstOrDefaultAsync(ct);
        if (applied?.Checkpoint == null || applied.Ordinal > work.SettledOrdinal ||
            await inputs.LongCountAsync(ct) != work.LastOrdinal || await inputs.AnyAsync(x => x.Ordinal > work.LastOrdinal, ct) ||
            await facts.LongCountAsync(x => x.Stage == "settled", ct) != work.LastOrdinal)
        {
            throw Blocked();
        }
        var input = await inputs.SingleOrDefaultAsync(x => x.Ordinal == applied.Ordinal, ct) ?? throw Blocked();
        var reserved = await facts.SingleOrDefaultAsync(x => x.Stage == "reserved" && x.Ordinal == applied.Ordinal, ct) ?? throw Blocked();
        SqlSignalStore.CheckFact(reserved, input.EvidenceDigest, applied.VisitId, applied.State);
        SqlSignalStore.CheckFact(applied, input.EvidenceDigest, applied.VisitId, applied.State);
        var terminal = Read<SignalCheckpoint>(applied.Checkpoint);
        if (!terminal.Completed || terminal.Reference != start.Reference || terminal.Ordinal != input.Ordinal ||
            terminal.VisitId != applied.VisitId || terminal.InputDigest != input.InputDigest || applied.AtUtc < reserved.AtUtc)
        {
            throw Blocked();
        }
        var entry = await db.Set<EntryWork>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.ScopeId == owner && x.RunId == run, ct);
        if (entry == null && !expectsEntry)
        {
            return;
        }
        var journal = db.Set<EntryAttemptFact>().Where(x => x.ScopeId == owner && x.RunId == run);
        if (entry == null || entry.GroupId != group || entry.Generation != generation || entry.ConfigurationDigest != configuration ||
            entry.ClaimId != null || entry.LeaseUntilUtc != null || entry.WakeUtc != null ||
            !await journal.AnyAsync(x => x.Stage == "resolved" && x.EvidenceDigest == input.InputDigest, ct) ||
            await journal.AnyAsync(x => x.Stage == "conflict", ct))
        {
            throw Blocked();
        }
    }
}
