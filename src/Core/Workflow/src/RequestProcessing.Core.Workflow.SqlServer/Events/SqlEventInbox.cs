using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.Events;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

namespace RequestProcessing.Core.Workflow.SqlServer.Events;

/// <summary>Reports one detached projection without its source payload.</summary>
/// <param name="Subject">Opaque projection identity.</param>
/// <param name="Revision">Highest applied subject revision.</param>
/// <param name="State">Bounded handler result.</param>
public sealed record EventView(string Subject, long Revision, string State);

/// <summary>Returns an isolated projection and its audit receipt for retention by the authorized host.</summary>
/// <param name="Views">Independent snapshots ordered by subject.</param>
/// <param name="ReceiptId">Unique reconstruction operation.</param>
/// <param name="AtUtc">Time of the authorized reconstruction.</param>
/// <param name="SubscriptionDigest">Exact requesting registration.</param>
/// <param name="Digest">SHA-256 of the ordered result.</param>
public sealed record EventReplay(IReadOnlyList<EventView> Views, Guid ReceiptId, DateTimeOffset AtUtc,
    string SubscriptionDigest, string Digest);

/// <summary>Describes a durable acceptance or processing decision.</summary>
/// <param name="Stage">Receipt, outcome or intervention code.</param>
/// <param name="Attempt">Attempt in the current budget.</param>
/// <param name="AtUtc">Database time of the observation.</param>
/// <param name="Reason">Bounded reason code for authorized intervention.</param>
public sealed record EventDecision(string Stage, int Attempt, DateTimeOffset AtUtc, string? Reason);

/// <summary>Persists independent subscriber acceptance, processing, redrive and monotonic projections.</summary>
public sealed class SqlEventInbox
{
    private readonly ReleaseCatalogRegistration catalog;
    private readonly WorkflowHandlers handlers;
    private readonly ISubscriptionAuthority authority;
    private readonly Dictionary<long, WorkflowSubscription> known = new();

    /// <summary>Installs an independently granted inbox for one recipient.</summary>
    /// <param name="catalog">Subscriber-owned SQL database, separate from the producer.</param>
    /// <param name="handlers">Typed pure projection handlers for this generation.</param>
    /// <param name="authority">Fresh recipient authorization at each operation.</param>
    /// <param name="retained">Other trusted generations needed to verify historical decisions.</param>
    public SqlEventInbox(ReleaseCatalogRegistration catalog, WorkflowHandlers handlers,
        ISubscriptionAuthority authority, params WorkflowSubscription[] retained)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(handlers);
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(retained);
        this.catalog = catalog;
        this.handlers = handlers;
        this.authority = authority;
        known.Add(Subscription.Generation, Subscription);
        foreach (var policy in retained)
        {
            if (policy == null || policy.Id != Subscription.Id || policy.Origin != Subscription.Origin ||
                !known.TryAdd(policy.Generation, policy))
            {
                throw new ReleaseFailure("subscription-conflict");
            }
        }
    }

    /// <summary>Identifies the sole generation selected for new deliveries.</summary>
    public WorkflowSubscription Subscription => handlers.Subscription;

    /// <summary>Commits receipt independently of processing and transport acknowledgement.</summary>
    /// <param name="fact">Verified event from the installed producer.</param>
    /// <param name="ct">Cancels before receipt commits.</param>
    /// <returns>Received, duplicate or conflict disposition for the stable event identity.</returns>
    public Task<string> AcceptAsync(WorkflowEvent fact, CancellationToken ct = default) =>
        catalog.ExecuteGuardedAsync(async db =>
        {
            Require(SubscriptionAction.Deliver);
            var body = WorkflowEventCodec.Encode(fact);
            if (!Subscription.Matches(fact))
            {
                throw new ReleaseFailure("event-route-mismatch");
            }
            var digest = SqlWorkflowEvents.Digest(body);
            var history = await Journal(db).Where(x => x.EventId == fact.Id).OrderBy(x => x.Sequence).ToListAsync(ct);
            if (history.Count != 0)
            {
                var original = history[0];
                Verify(original, SubscriptionAction.Deliver);
                if (original.Digest == digest)
                {
                    return "duplicate";
                }
                if (!history.Any(x => x.Stage == "conflict" && x.Digest == digest))
                {
                    await AppendAsync(db, history, "conflict", 0, ct, digest: digest);
                }
                return "conflict";
            }
            db.Add(new EventInbox
            {
                Source = fact.Source,
                Scope = fact.Scope,
                SubscriptionId = Subscription.Id,
                Generation = Subscription.Generation,
                SubscriptionDigest = Subscription.Digest,
                EventId = fact.Id,
                Subject = fact.Subject,
                Revision = fact.Revision,
                Sequence = 1,
                Stage = "received",
                Attempt = 0,
                AtUtc = await SqlSubscriptionStore.NowAsync(db, ct),
                Body = body,
                Digest = digest
            });
            await db.SaveChangesAsync(ct);
            return "received";
        }, ct);

    /// <summary>Discovers recoverable work independently of transport acknowledgement.</summary>
    /// <param name="limit">Maximum number of event identities, between one and one hundred.</param>
    /// <param name="ct">Cancels discovery.</param>
    /// <returns>Pending identities for the exact installed policy.</returns>
    public Task<IReadOnlyList<string>> PendingAsync(int limit, CancellationToken ct = default) =>
        catalog.ExecuteGuardedAsync<IReadOnlyList<string>>(async db =>
        {
            Require(SubscriptionAction.Deliver);
            if (limit is < 1 or > 100)
            {
                throw new ArgumentOutOfRangeException(nameof(limit));
            }
            var rows = Journal(db);
            return await rows.Where(x => x.SubscriptionDigest == Subscription.Digest &&
                (x.Stage == "received" || x.Stage == "failed" || x.Stage == "redriven") &&
                !rows.Any(y => y.EventId == x.EventId && y.Sequence > x.Sequence && y.Stage != "conflict"))
                .OrderBy(x => x.AtUtc).ThenBy(x => x.EventId).Take(limit).Select(x => x.EventId).ToArrayAsync(ct);
        }, ct);

    /// <summary>Applies a pure typed projection and commits the durable result in one local transaction.</summary>
    /// <param name="eventId">Original accepted producer identity.</param>
    /// <param name="ct">Cancels before commit.</param>
    /// <returns>The current disposition, preserving previously completed or quarantined decisions.</returns>
    public Task<string> ProcessAsync(string eventId, CancellationToken ct = default) =>
        catalog.ExecuteGuardedAsync(async db =>
        {
            var history = await LoadAsync(db, eventId, SubscriptionAction.Deliver, ct);
            var previous = history.Last(x => x.Stage != "conflict");
            if (previous.Stage is not ("received" or "failed" or "redriven"))
            {
                return previous.Stage;
            }
            var fact = Restore(history[0], SubscriptionAction.Deliver);
            var attempt = previous.Attempt + 1;
            var latest = await LatestAsync(db, fact.Subject, SubscriptionAction.Deliver, ct);
            if (latest != null)
            {
                var winner = latest.Value.Fact;
                if (winner.Data.Release != fact.Data.Release ||
                    winner.Revision == fact.Revision && winner.Data != fact.Data ||
                    winner.Revision < fact.Revision && winner.Data is TaskClosedV1)
                {
                    return await AppendAsync(db, history, "contradiction", attempt, ct);
                }
                if (winner.Revision >= fact.Revision)
                {
                    return await AppendAsync(db, history, "obsolete", attempt, ct);
                }
            }

            WorkflowProjection result;
            try
            {
                result = handlers.Project(fact);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                var stage = attempt >= Subscription.AttemptLimit ? "quarantined" : "failed";
                return await AppendAsync(db, history, stage, attempt, ct);
            }
            Require(SubscriptionAction.Deliver);
            return await AppendAsync(db, history, "applied", attempt, ct, state: result.State);
        }, ct);

    /// <summary>Opens a fresh bounded budget for the original quarantined event after review.</summary>
    /// <param name="eventId">Original event identity.</param>
    /// <param name="reason">A short opaque intervention code, never free-form operator text.</param>
    /// <param name="ct">Cancels before the intervention commits.</param>
    /// <returns>Completion after the decision is durable. Processing remains a separate operation.</returns>
    public Task RedriveAsync(string eventId, string reason, CancellationToken ct = default) =>
        catalog.ExecuteGuardedAsync(async db =>
        {
            var history = await LoadAsync(db, eventId, SubscriptionAction.Redrive, ct);
            if (history.Last(x => x.Stage != "conflict").Stage != "quarantined" ||
                reason is not { Length: >= 1 and <= 64 } ||
                !reason.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
            {
                throw new ReleaseFailure("invalid-redrive");
            }
            return await AppendAsync(db, history, "redriven", 0, ct, reason: reason);
        }, ct);

    /// <summary>Inspects receiver decisions for an authorized event without disclosing its body.</summary>
    /// <param name="eventId">Original event identity.</param>
    /// <param name="ct">Cancels inspection.</param>
    /// <returns>Receipt, attempts, conflicts and interventions in commit order.</returns>
    public Task<IReadOnlyList<EventDecision>> HistoryAsync(string eventId, CancellationToken ct = default) =>
        catalog.ExecuteGuardedAsync<IReadOnlyList<EventDecision>>(async db =>
        {
            Require(SubscriptionAction.Inspect);
            var history = await Journal(db).Where(x => x.EventId == eventId).OrderBy(x => x.Sequence).ToListAsync(ct);
            return history.Select(row =>
            {
                Verify(row, SubscriptionAction.Inspect);
                return new EventDecision(row.Stage, row.Attempt, row.AtUtc, row.Reason);
            }).ToArray();
        }, ct);

    /// <summary>Reads the highest approved revision, independent of queue order.</summary>
    /// <param name="subject">Exact opaque subject.</param>
    /// <param name="ct">Cancels inspection.</param>
    /// <returns>The committed view or null when no projection exists.</returns>
    public Task<EventView?> CurrentAsync(string subject, CancellationToken ct = default) =>
        catalog.ExecuteGuardedAsync<EventView?>(async db =>
        {
            Require(SubscriptionAction.Inspect);
            return (await LatestAsync(db, subject, SubscriptionAction.Inspect, ct))?.View;
        }, ct);

    /// <summary>Reconstructs a detached projection from accepted facts and recorded handler results alone.</summary>
    /// <param name="ct">Cancels replay without changing the live inbox.</param>
    /// <returns>Latest state by subject and a receipt for the host's independent audit log.</returns>
    public Task<EventReplay> RebuildAsync(CancellationToken ct = default) =>
        catalog.ExecuteGuardedAsync(async db =>
        {
            Require(SubscriptionAction.Rebuild);
            var rows = Journal(db);
            var decisions = await rows.Where(x => x.Stage == "applied")
                .LeftJoin(rows.Where(x => x.Sequence == 1), x => x.EventId, x => x.EventId,
                    (decision, receipt) => new { decision, receipt }).OrderBy(x => x.decision.Revision).ToListAsync(ct);
            var views = new Dictionary<string, EventView>(StringComparer.Ordinal);
            foreach (var item in decisions)
            {
                var restored = ReadApplied(item.decision, item.receipt, SubscriptionAction.Rebuild).View;
                views[restored.Subject] = restored;
            }
            var ordered = views.Values.OrderBy(x => x.Subject, StringComparer.Ordinal).ToArray();
            var digest = SqlWorkflowEvents.Digest(JsonSerializer.SerializeToUtf8Bytes(ordered));
            return new EventReplay(Array.AsReadOnly(ordered), Guid.NewGuid(), await SqlSubscriptionStore.NowAsync(db, ct),
                Subscription.Digest, digest);
        }, ct);

    private async Task<(WorkflowEvent Fact, EventView View)?> LatestAsync(ReleaseCatalogDbContext db, string subject,
        SubscriptionAction action, CancellationToken ct)
    {
        var rows = Journal(db);
        var winner = await rows.Where(x => x.Subject == subject && x.Stage == "applied")
            .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
        if (winner == null)
        {
            return null;
        }
        var receipt = await rows.SingleOrDefaultAsync(x => x.EventId == winner.EventId && x.Sequence == 1, ct);
        return ReadApplied(winner, receipt, action);
    }

    private (WorkflowEvent Fact, EventView View) ReadApplied(EventInbox applied, EventInbox? receipt,
        SubscriptionAction action)
    {
        Verify(applied, action);
        if (receipt == null || applied.Subject != receipt.Subject || applied.Revision != receipt.Revision ||
            applied.SubscriptionDigest != receipt.SubscriptionDigest || applied.Digest != Seal(receipt, applied.State!))
        {
            throw new ReleaseFailure("corrupt-inbox");
        }
        var original = Restore(receipt, action);
        return (original, new EventView(original.Subject, original.Revision, applied.State!));
    }

    private static string Seal(EventInbox receipt, string state) =>
        SqlWorkflowEvents.Digest(JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "workflow.event-projection.v1",
            receipt.SubscriptionDigest,
            receipt.EventId,
            receipt.Subject,
            receipt.Revision,
            receipt.Digest,
            state
        }));

    private IQueryable<EventInbox> Journal(ReleaseCatalogDbContext db) =>
        db.Set<EventInbox>().AsNoTracking().Where(x => x.Source == Subscription.Origin.Source &&
            x.Scope == Subscription.Origin.Scope && x.SubscriptionId == Subscription.Id);

    private void Require(SubscriptionAction action) => SqlSubscriptionStore.Require(authority, Subscription, action);

    private WorkflowSubscription Verify(EventInbox row, SubscriptionAction action)
    {
        if (!known.TryGetValue(row.Generation, out var policy) || policy.Digest != row.SubscriptionDigest)
        {
            throw new ReleaseFailure("subscription-forbidden");
        }
        SqlSubscriptionStore.Require(authority, policy, action);
        return policy;
    }

    private WorkflowEvent Restore(EventInbox receipt, SubscriptionAction action)
    {
        var policy = Verify(receipt, action);
        var fact = WorkflowEventCodec.Decode(receipt.Body!);
        if (receipt.EventId != fact.Id || receipt.Subject != fact.Subject || receipt.Revision != fact.Revision ||
            receipt.Digest != SqlWorkflowEvents.Digest(receipt.Body!) || !policy.Matches(fact))
        {
            throw new ReleaseFailure("corrupt-inbox");
        }
        return fact;
    }

    private async Task<List<EventInbox>> LoadAsync(ReleaseCatalogDbContext db, string id, SubscriptionAction action,
        CancellationToken ct)
    {
        Require(action);
        var rows = await Journal(db).Where(x => x.EventId == id).OrderBy(x => x.Sequence).ToListAsync(ct);
        if (rows.Count == 0 || rows[0].EventId != id || rows[0].SubscriptionDigest != Subscription.Digest)
        {
            throw new ReleaseFailure("subscription-missing");
        }
        return rows;
    }

    private static async Task<string> AppendAsync(ReleaseCatalogDbContext db, List<EventInbox> history, string stage,
        int attempt, CancellationToken ct, string? state = null, string? reason = null, string? digest = null)
    {
        var receipt = history[0];
        db.Add(new EventInbox
        {
            Source = receipt.Source,
            Scope = receipt.Scope,
            SubscriptionId = receipt.SubscriptionId,
            Generation = receipt.Generation,
            SubscriptionDigest = receipt.SubscriptionDigest,
            EventId = receipt.EventId,
            Subject = receipt.Subject,
            Revision = receipt.Revision,
            Sequence = checked(history[^1].Sequence + 1),
            Stage = stage,
            Attempt = attempt,
            AtUtc = await SqlSubscriptionStore.NowAsync(db, ct),
            State = state,
            Reason = reason,
            Digest = state != null ? Seal(receipt, state) : digest ?? receipt.Digest
        });
        await db.SaveChangesAsync(ct);
        return stage;
    }
}
