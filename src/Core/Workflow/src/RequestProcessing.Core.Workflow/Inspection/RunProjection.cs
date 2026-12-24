using System.Text.Json;

namespace RequestProcessing.Core.Workflow.Inspection;

/// <summary>Reduces an isolated authorized run in source order, stopping before the first unproved change.</summary>
internal sealed class RunProjection
{
    private static readonly string[] Priority = ["blocked", "failed", "retrying", "running", "queued", "awaiting"];
    private readonly List<VisitView> visits = [];
    private readonly Dictionary<string, IssueView> issues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Visit, MeasuredWork Work)> measured = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> operations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (RunObligation Fact, DateTimeOffset Since)> active = new(StringComparer.Ordinal);
    private readonly HashSet<string> events = new(StringComparer.Ordinal);
    private readonly HashSet<string> occurrences = new(StringComparer.Ordinal);
    private readonly InspectionGrant grant;
    private string? currentNode;

    /// <summary>Gets the redacted current state.</summary>
    internal RunSummary Summary
    {
        get; private set;
    }

    /// <summary>Gets the visit sequence with later incident and operation links.</summary>
    internal IReadOnlyList<VisitView> Visits => visits;

    /// <summary>Gets the current obligations, ordered by impact.</summary>
    internal IReadOnlyList<ObligationView> Outstanding => visits.LastOrDefault()?.Obligations ?? [];

    /// <summary>Gets the authorized invocation facts, independently of the latest status.</summary>
    internal List<AttemptView> Attempts { get; } = [];

    /// <summary>Gets the authorized incidents including closed ones.</summary>
    internal IEnumerable<IssueView> Issues => grant.Diagnostics ? issues.Values.Select(i =>
        grant.ShowOperations ? i : i with
        {
            OperationId = null
        }) : [];

    /// <summary>Replays one contiguous prefix and never advances the producer checkpoint.</summary>
    internal RunProjection(RunEvidence run, InspectionGrant grant, InspectionSlice slice, DateTimeOffset asOf)
    {
        this.grant = grant;
        Summary = new(run.RunId, run.Definition, run.Release, run.Machine, run.Purpose, run.AcceptedUtc,
            null, 0, 0, "intake", run.AcceptedUtc, run.AcceptedUtc, null, 0, 0, null, null, null, null, false, 0, null,
            grant.Diagnostics && grant.Correlation && Safe(run.CorrelationId) ? run.CorrelationId : null,
            grant.ShowPlacement ? run.Placement : null, slice.Stale, slice.Partial);
        var previous = run.AcceptedUtc;
        foreach (var group in run.Observations.GroupBy(o => o.Sequence).OrderBy(g => g.Key))
        {
            var item = group.First();
            if (group.Key != Summary.Sequence + 1 || group.Key > run.HighWater ||
                group.Skip(1).Any(other => JsonSerializer.Serialize(other) != JsonSerializer.Serialize(item)) ||
                item.AtUtc < previous || item.AtUtc > slice.ObservedUtc || !Accept(item))
            {
                Summary = Summary with
                {
                    Partial = true,
                    Stale = true
                };
                break;
            }
            Apply(item, asOf);
            previous = item.AtUtc;
        }
        if (Summary.Sequence != run.HighWater)
        {
            Summary = Summary with
            {
                Partial = true,
                Stale = true
            };
        }
        var operationLinks = operations.ToLookup(p => p.Value, p => p.Key);
        var progressLinks = measured.Values.ToLookup(p => p.Visit, p => p.Work);
        var issueLinks = issues.Values.ToLookup(i => i.VisitId, i => i.Id);
        for (int i = 0; i < visits.Count; i++)
        {
            var v = visits[i];
            visits[i] = v with
            {
                Operations = grant.ShowOperations ? operationLinks[v.VisitId].ToArray() : [],
                Progress = grant.ShowOperations ? progressLinks[v.VisitId].ToArray() : [],
                Issues = grant.Diagnostics ? issueLinks[v.VisitId].ToArray() : []
            };
        }
    }

    /// <summary>Restricts returned public identifiers to bounded technical references.</summary>
    internal static bool Safe(string? id) => id is { Length: > 0 and <= 192 } &&
        !id.Contains("//", StringComparison.Ordinal) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '@' or '-' or '/' or ':');

    /// <summary>Checks occurrence continuity, wait identity, incident provenance and measurement contracts.</summary>
    private bool Accept(RunObservation o)
    {
        var last = visits.LastOrDefault();
        bool entering = o.Visit == visits.Count + 1;
        bool Known(string? id) => id == null || id == o.VisitId || occurrences.Contains(id);
        bool followUp = Summary.CompletedUtc != null;
        if (followUp && (entering || !o.Terminal || o.Issue == null || o.Progress != null ||
            o.Attempt is { Stage: not "conflict" }) || !Safe(o.EventId) || !events.Add(o.EventId) ||
            !Safe(o.VisitId) || !Safe(o.Node) || o.TaskId != null && !Safe(o.TaskId) ||
            o.Revision < Math.Max(1, Summary.Revision) || o.AtUtc.Offset != TimeSpan.Zero ||
            (entering ? occurrences.Contains(o.VisitId)
                : last == null || o.Visit != last.Visit || o.VisitId != last.VisitId || o.Node != currentNode) ||
            o.Obligations is not { Count: <= 64 } || o.Obligations.DistinctBy(a => a.Id).Count() != o.Obligations.Count ||
            (o.Terminal ? !entering && !followUp || o.Obligations.Count != 0 : !o.Obligations.Any(a => a.Required)))
        {
            return false;
        }
        foreach (var a in o.Obligations)
        {
            if (!Safe(a.Id) || a.OperationId != null && !Safe(a.OperationId) || !Priority.Contains(a.Status) ||
                a.WaitKind is not (null or "human" or "timer" or "signal" or "operation") ||
                a.Status == "awaiting" && a.WaitKind == null || a.Status == "retrying" && a.DueUtc == null ||
                a.DueUtc is { } due && due.Offset != TimeSpan.Zero)
            {
                return false;
            }
        }
        if (o.Attempt is { } a1 && (!Safe(a1.AttemptId) || !Safe(a1.OperationId) || !Safe(a1.Policy) ||
            a1.Number < 1 || a1.Number > a1.Limit || a1.Probe < 0 || !Known(a1.OriginVisitId) ||
            a1.OriginVisitId != null && operations.TryGetValue(a1.OperationId, out var origin) && origin != a1.OriginVisitId))
        {
            return false;
        }
        if (o.Issue is { } issue)
        {
            bool known = issues.TryGetValue(issue.Id, out var prior);
            if (!Safe(issue.Id) || issue.OperationId != null && !Safe(issue.OperationId) || !Known(issue.OriginVisitId) ||
                prior?.ResolvedUtc != null || !known && issue.Resolution != null ||
                issue.Resolution is not (null or "owner-receipt" or "recovered" or "superseded" or "verified") ||
                known && (issue.OriginVisitId != null && prior!.VisitId != issue.OriginVisitId ||
                    issue.OperationId != null && issue.OperationId != prior!.OperationId))
            {
                return false;
            }
        }
        if (o.Progress is { } m && (!Safe(m.OperationId) || !Safe(m.Contract) || !Safe(m.Unit) ||
            m.Sequence < 1 || m.Value < 0 || m.Total < 1 || m.Value > m.Total ||
            measured.TryGetValue(m.OperationId, out var past) && (m.Sequence <= past.Work.Sequence ||
            m.Value < past.Work.Value || past.Work.Total != m.Total || past.Work.Unit != m.Unit || past.Work.Contract != m.Contract)))
        {
            return false;
        }
        return true;
    }

    /// <summary>Applies an approved snapshot while retaining source times for unchanged clocks.</summary>
    private void Apply(RunObservation o, DateTimeOffset asOf)
    {
        bool entering = visits.Count < o.Visit;
        var prior = visits.LastOrDefault();
        if (entering && prior != null)
        {
            visits[^1] = prior with
            {
                ExitedUtc = o.AtUtc,
                ExitReason = o.ExitReason is "signal" or "result" or "timeout" or "transfer" ? o.ExitReason : "transition"
            };
        }
        var rows = o.Obligations.OrderByDescending(a => a.Required).ThenBy(a => Array.IndexOf(Priority, a.Status))
            .ThenBy(a => a.Id, StringComparer.Ordinal).Select(a =>
            {
                var since = active.TryGetValue(a.Id, out var old) && old.Fact.Status == a.Status &&
                    old.Fact.WaitKind == a.WaitKind && old.Fact.OperationId == a.OperationId ? old.Since : o.AtUtc;
                return (Fact: a, Since: since);
            }).ToArray();
        active.Clear();
        foreach (var row in rows)
        {
            active.Add(row.Fact.Id, row);
            if (row.Fact.OperationId is { } operation)
            {
                operations.TryAdd(operation, o.Attempt?.OperationId == operation ? o.Attempt.OriginVisitId ?? o.VisitId : o.VisitId);
            }
        }
        var obligations = rows.Select(r => new ObligationView(r.Fact.Status, r.Fact.WaitKind, r.Since, r.Fact.DueUtc,
            grant.ShowOperations ? r.Fact.OperationId : null, r.Fact.Required)).ToArray();
        var first = obligations.FirstOrDefault();
        var status = o.Terminal ? "completed" : first!.Status;
        var since = entering || Summary.Status != status ? o.AtUtc : Summary.StatusSinceUtc;
        currentNode = o.Node;
        var node = !o.Terminal || grant.TerminalLabels ? o.Node : null;
        var visit = new VisitView(o.VisitId, o.Visit, node, status, entering ? o.AtUtc : prior!.EnteredUtc, since,
            o.Terminal ? Summary.CompletedUtc ?? o.AtUtc : null, o.Terminal ? "completed" : null, grant.ShowOperations ? o.TaskId : null,
            obligations, [], [], []);
        if (entering)
        {
            occurrences.Add(o.VisitId);
            visits.Add(visit);
        }
        else
        {
            visits[^1] = visit;
        }

        bool progress = entering;
        if (o.Progress is { } m)
        {
            progress |= m.Value > (measured.TryGetValue(m.OperationId, out var old) ? old.Work.Value : 0);
            operations.TryAdd(m.OperationId, o.VisitId);
            measured[m.OperationId] = (operations[m.OperationId], m);
        }
        if (o.Attempt is { } a)
        {
            operations.TryAdd(a.OperationId, a.OriginVisitId ?? o.VisitId);
            var stage = a.Stage is "reserved" or "decision" or "probe" or "resolved" or "conflict" or
                "redelivery" or "wake" or "applied" ? a.Stage : "unknown";
            progress |= stage is "resolved" or "applied";
            if (grant.ShowOperations)
            {
                Attempts.Add(new(o.Sequence, operations[a.OperationId], a.OperationId, a.AttemptId, a.Number, a.Limit,
                    a.Policy, stage, grant.Diagnostics ? Disposition(a.Code) : null, a.Probe, o.AtUtc, a.DueUtc,
                    Safe(a.Receipt) ? a.Receipt : null));
            }
        }
        if (o.Issue is { } issue)
        {
            Record(issue, o);
        }
        var open = issues.Values.Where(i => i.ResolvedUtc == null).ToArray();
        Summary = Summary with
        {
            Revision = o.Revision,
            Sequence = o.Sequence,
            StartedUtc = Summary.StartedUtc ?? o.AtUtc,
            Visit = o.Visit,
            Node = node,
            Status = status,
            StatusSinceUtc = since,
            LastProgressUtc = progress ? o.AtUtc : Summary.LastProgressUtc,
            CompletedVisits = o.Terminal ? o.Visit : o.Visit - 1,
            CompletedUtc = o.Terminal ? Summary.CompletedUtc ?? o.AtUtc : null,
            WaitKind = first?.WaitKind,
            WaitSinceUtc = first?.WaitKind == null ? null : first.SinceUtc,
            DueUtc = first?.DueUtc,
            Overdue = obligations.Any(a => a.DueUtc < asOf),
            OpenIssues = open.Length,
            LatestCode = grant.Diagnostics ? open.MaxBy(i => i.History[^1].Sequence)?.Code : null
        };
    }

    /// <summary>Groups only reports for the same incident and preserves its original occurrence.</summary>
    private void Record(IssueEvidence issue, RunObservation o)
    {
        var (code, message) = issue.Code switch
        {
            "decision.uncertain" => (issue.Code, "Awaiting confirmation of the original decision."),
            "operation.exhausted" => (issue.Code, "No further automatic attempt is allowed."),
            "delivery.transient" => (issue.Code, "A safe retry has been scheduled."),
            "dependency.missing" => (issue.Code, "A required capability is unavailable."),
            "assignment.unavailable" => (issue.Code, "A required assignment is unavailable."),
            "result.conflict" => (issue.Code, "Evidence conflicts with the recorded outcome."),
            _ => ("operation.issue", "Review the affected operation.")
        };
        issues.TryGetValue(issue.Id, out var prior);
        var resolution = issue.Resolution;
        var action = resolution != null ? "resolved" : prior == null ? "opened" : "updated";
        var history = new List<IssueChange>(prior?.History ?? []) { new(o.Sequence, o.AtUtc, action, code, resolution) };
        issues[issue.Id] = resolution != null
            ? prior! with
            {
                History = history,
                ResolvedUtc = o.AtUtc
            }
            : new(issue.Id, prior?.VisitId ?? issue.OriginVisitId ?? o.VisitId, issue.OperationId ?? prior?.OperationId,
                code, code == "delivery.transient" ? "warning" : "error", message,
                prior?.FirstUtc ?? o.AtUtc, o.AtUtc, (prior?.Count ?? 0) + 1, null, history);
    }

    /// <summary>Maps diagnostic evidence to the installed technical vocabulary.</summary>
    private static string Disposition(string code) => code switch
    {
        "initial" or "retry" or "manual-read" or "receipt-query" or "retry-scheduled" or "window-exhausted" or
        "attempt-exhausted" or "permanent" or "policy-denied" or "unknown-effect" or "unresolved-probe" or
        "awaiting-result" or "owner-receipt" or "result-conflict" or "applied" => code,
        _ => "unknown"
    };
}
