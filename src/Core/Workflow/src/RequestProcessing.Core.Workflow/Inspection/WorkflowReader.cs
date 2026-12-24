using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Telemetry;

namespace RequestProcessing.Core.Workflow.Inspection;

/// <summary>Reads verified progress and historical evidence under the host's current inspection permissions.</summary>
public sealed class WorkflowReader
{
    private readonly IInspectionSource source;
    private readonly Func<CancellationToken, Task<InspectionGrant?>> authorize;
    private readonly InspectionCursor cursors;
    private readonly TimeProvider clock;

    /// <summary>Installs a reader independently of execution credentials and command routes.</summary>
    /// <param name="source">Trusted bounded source authorized to read this installation.</param>
    /// <param name="authorize">Resolves a current grant per call from an authenticated host context.</param>
    /// <param name="cursorKey">Random dedicated 32-byte secret shared only by replicas of this reader.</param>
    /// <param name="clock">Clock for paging and age calculation.</param>
    public WorkflowReader(IInspectionSource source, Func<CancellationToken, Task<InspectionGrant?>> authorize,
        byte[] cursorKey, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(authorize);
        this.source = source;
        this.authorize = authorize;
        cursors = new(cursorKey);
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Lists the oldest matching statuses first and counts that same authorized set.</summary>
    /// <param name="filter">Optional equality and strict age restrictions.</param>
    /// <param name="limit">Page size from one through 100.</param>
    /// <param name="cursor">Unmodified continuation of this query.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>One scoped page including any coverage limitation.</returns>
    public async Task<InspectionPage<RunSummary>> ListRunsAsync(RunFilter? filter = null, int limit = 25,
        string? cursor = null, CancellationToken cancellationToken = default)
    {
        filter ??= new();
        var view = await LoadAsync(g =>
        {
            if ((filter.Code != null && !g.Diagnostics) || (filter.CorrelationId != null && !(g.Diagnostics && g.Correlation)))
            {
                throw new InspectionFailure("forbidden");
            }
            if (filter.StatusLongerThan < TimeSpan.Zero || filter.WaitLongerThan < TimeSpan.Zero ||
                new[] { filter.Status, filter.Definition, filter.Release, filter.Node, filter.WaitKind, filter.Code,
                    filter.RunId, filter.CorrelationId }.Any(id => id != null && !RunProjection.Safe(id)))
            {
                throw new InspectionFailure("invalid-query");
            }
        }, new
        {
            query = "runs",
            filter
        }, limit, cursor, cancellationToken);
        var rows = view.Runs.Where(r => Matches(r, filter, view.Coverage.AsOfUtc)).Select(r => r.Summary);
        return Page(rows, s => Key(s.StatusSinceUtc.UtcTicks) + s.RunId, view, limit);
    }

    /// <summary>Inspects one opaque run under a fresh grant, including the ordered visit timeline.</summary>
    /// <param name="runId">Original run reference.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Visible evidence or null for an unknown or out-of-scope reference.</returns>
    public async Task<RunDetail?> InspectRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        var view = await LoadAsync(_ => RequireId(runId), null, 1, null, cancellationToken);
        var run = view.Find(runId);
        return run == null ? null : new(run.Summary, run.Visits, run.Outstanding, view.Coverage);
    }

    /// <summary>Inspects an occurrence including permitted evidence that arrived after exit.</summary>
    /// <param name="runId">Visible run reference.</param>
    /// <param name="visitId">Original occurrence identity.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The occurrence with authorized links or null if unavailable to this reader.</returns>
    public async Task<VisitDetail?> InspectVisitAsync(string runId, string visitId,
        CancellationToken cancellationToken = default)
    {
        var view = await LoadAsync(_ => RequireId(runId, visitId), null, 1, null, cancellationToken);
        var run = view.Find(runId);
        var visit = run?.Visits.SingleOrDefault(v => v.VisitId == visitId);
        if (visit == null && run != null && (run.Summary.Partial || run.Summary.Stale || !view.Coverage.Available))
        {
            throw new InspectionFailure("unavailable");
        }
        return visit == null ? null : new(visit, run!.Attempts.Where(a => a.VisitId == visitId).ToArray(),
            run.Issues.Where(i => i.VisitId == visitId).ToArray(), view.Coverage);
    }

    /// <summary>Follows one logical operation across retries, linked probes and receipt confirmation.</summary>
    /// <param name="runId">Visible run reference.</param>
    /// <param name="operationId">Original logical operation.</param>
    /// <param name="limit">Page size from one through 100.</param>
    /// <param name="cursor">Opaque continuation.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Chronological facts with technical codes only for a diagnostic reader.</returns>
    public async Task<InspectionPage<AttemptView>> ListAttemptsAsync(string runId, string operationId,
        int limit = 25, string? cursor = null, CancellationToken cancellationToken = default)
    {
        var view = await LoadAsync(g =>
        {
            if (!g.ShowOperations)
            {
                throw new InspectionFailure("forbidden");
            }
            RequireId(runId, operationId);
        }, new
        {
            query = "attempts",
            runId,
            operationId
        }, limit, cursor, cancellationToken);
        var attempts = view.Find(runId)?.Attempts.Where(a => a.OperationId == operationId) ?? [];
        return Page(attempts, a => Key(a.Sequence), view, limit);
    }

    /// <summary>Reads open and resolved issues for one run with optional occurrence and incident selection.</summary>
    /// <param name="runId">Visible run reference.</param>
    /// <param name="visitId">Occurrence filter.</param>
    /// <param name="issueId">Incident filter.</param>
    /// <param name="limit">Page size from one through 100.</param>
    /// <param name="cursor">Opaque continuation.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Incident history ordered by original occurrence.</returns>
    public async Task<InspectionPage<IssueView>> ListIssuesAsync(string runId, string? visitId = null, string? issueId = null,
        int limit = 25, string? cursor = null, CancellationToken cancellationToken = default)
    {
        var view = await LoadAsync(g =>
        {
            if (!g.Diagnostics)
            {
                throw new InspectionFailure("forbidden");
            }
            RequireId(runId, visitId ?? runId, issueId ?? runId);
        }, new
        {
            query = "issues",
            runId,
            visitId,
            issueId
        }, limit, cursor, cancellationToken);
        var issues = view.Find(runId)?.Issues.Where(i => (visitId == null || visitId == i.VisitId)
            && (issueId == null || issueId == i.Id)) ?? [];
        return Page(issues, i => Key(i.FirstUtc.UtcTicks) + i.Id, view, limit);
    }

    /// <summary>Maintains a fixed width ordinal key across host cultures.</summary>
    private static string Key(long number) => number.ToString("D19", CultureInfo.InvariantCulture);

    /// <summary>Rejects arbitrary strings and unbounded identifiers before calling the source.</summary>
    private static void RequireId(params string[] ids)
    {
        if (ids.Any(id => !RunProjection.Safe(id)))
        {
            throw new InspectionFailure("invalid-query");
        }
    }

    /// <summary>Applies authorized criteria to the same obligation when selecting wait type and age.</summary>
    private static bool Matches(RunProjection run, RunFilter f, DateTimeOffset now)
    {
        var s = run.Summary;
        return (f.Status == null || s.Status == f.Status) && (f.Definition == null || s.Definition == f.Definition)
            && (f.Release == null || s.Release == f.Release) && (f.Node == null || s.Node == f.Node)
            && (f.RunId == null || s.RunId == f.RunId) && (f.CorrelationId == null || s.CorrelationId == f.CorrelationId)
            && (f.HasOpenIssue == null || f.HasOpenIssue == (s.OpenIssues > 0))
            && (f.Code == null || run.Issues.Any(i => i.ResolvedUtc == null && i.Code == f.Code))
            && (f.StatusLongerThan == null || now - s.StatusSinceUtc > f.StatusLongerThan)
            && (f.WaitKind == null && f.WaitLongerThan == null || run.Outstanding.Any(a => a.Required && a.WaitKind != null
                && (f.WaitKind == null || f.WaitKind == a.WaitKind)
                && (f.WaitLongerThan == null || now - a.SinceUtc > f.WaitLongerThan)));
    }

    /// <summary>Holds the authorized data for exactly one call.</summary>
    private sealed record Snapshot(RunProjection[] Runs, InspectionCoverage Coverage, string After, byte[] Binding)
    {
        /// <summary>Distinguishes a missed lookup in a complete view from a missing source.</summary>
        internal RunProjection? Find(string id)
        {
            var run = Runs.SingleOrDefault(r => r.Summary.RunId == id);
            if (run == null && (Coverage.Partial || Coverage.Stale || !Coverage.Available))
            {
                throw new InspectionFailure("unavailable");
            }
            return run;
        }
    }

    /// <summary>Resolves the host authority and rejects incomplete or invalid grants.</summary>
    private async Task<InspectionGrant> GrantAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var g = await authorize(ct);
            if (g is { PermissionRevision: > 0, Scope: not null, Placement: not null })
            {
                ReleaseScope.Coordinate(g.Actor);
                ReleaseScope.Coordinate(g.Owner);
                if (g.Tenant != null)
                {
                    ReleaseScope.Coordinate(g.Tenant);
                }
                if (new[] { g.SubjectNamespace, g.Purpose, g.Release }.All(s => s == null || RunProjection.Safe(s)))
                {
                    return g;
                }
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new InspectionFailure("forbidden");
        }
        throw new InspectionFailure("forbidden");
    }

    /// <summary>Scopes evidence before any count, filter, key, link or measurement becomes visible.</summary>
    private async Task<Snapshot> LoadAsync(Action<InspectionGrant> check, object? query, int limit, string? cursor, CancellationToken ct)
    {
        var grant = await GrantAsync(ct);
        check(grant);
        if (limit is < 1 or > 100)
        {
            throw new InspectionFailure("invalid-query");
        }
        InspectionSlice slice;
        try
        {
            slice = await source.ReadAsync(grant, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new InspectionFailure("unavailable");
        }
        if (await GrantAsync(ct) != grant)
        {
            throw new InspectionFailure("forbidden");
        }
        if (slice is not { Runs.Count: <= 500 } || slice.ObservedUtc.Offset != TimeSpan.Zero || slice.Backlog < 0)
        {
            throw new InspectionFailure("unavailable");
        }
        var rows = slice.Runs.Where(r => r.Scope == grant.Scope && r.Tenant == grant.Tenant && r.Placement == grant.Placement
            && r.Owner == grant.Owner && (grant.SubjectNamespace == null || r.SubjectNamespace == grant.SubjectNamespace)
            && (grant.Purpose == null || r.Purpose == grant.Purpose) && (grant.Release == null || r.Release == grant.Release))
            .OrderBy(r => r.RunId, StringComparer.Ordinal).ToArray();
        if (rows.Any(r => r.Observations is not { Count: <= 2048 } || r.HighWater < 0 ||
            r.AcceptedUtc.Offset != TimeSpan.Zero || r.AcceptedUtc > slice.ObservedUtc ||
            !RunProjection.Safe(r.RunId) || !RunProjection.Safe(r.Release) || !RunProjection.Safe(r.Machine) ||
            !RunProjection.Safe(r.Definition) || !RunProjection.Safe(r.Purpose)) ||
            rows.DistinctBy(r => r.RunId).Count() != rows.Length || rows.Sum(r => r.Observations.Count) > 16384)
        {
            throw new InspectionFailure("unavailable");
        }

        bool showSource = grant.Diagnostics && rows.Length == slice.Runs.Count;
        long backlog = showSource ? slice.Backlog : 0;
        var ready = showSource ? slice.OldestReadyUtc : null;
        var latest = showSource ? slice.LatestSourceUtc : null;
        var through = showSource ? slice.ProjectedThroughUtc : null;
        var now = clock.GetUtcNow();
        var binding = query == null ? [] : SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            grant,
            query,
            limit,
            rows,
            slice.Partial,
            slice.Stale,
            slice.Available,
            backlog,
            ready,
            latest,
            through
        }));
        var position = cursors.Open(cursor, binding, now);
        var runs = rows.Select(r => new RunProjection(r, grant, slice, position.AsOfUtc)).ToArray();
        bool partial = slice.Partial || !slice.Available || runs.Any(r => r.Summary.Partial);
        bool stale = slice.Stale || !slice.Available || runs.Any(r => r.Summary.Stale);
        var oldest = runs.SelectMany(r => r.Outstanding).Where(a => a.WaitKind != null)
            .Select(a => (DateTimeOffset?)a.SinceUtc).Min();
        var health = WorkflowHealth.Observe(position.AsOfUtc, backlog, ready, oldest, latest, through, partial, stale, slice.Available);
        ct.ThrowIfCancellationRequested();
        return new(runs, new(position.AsOfUtc, slice.ObservedUtc, partial, stale, slice.Available, health), position.After, binding);
    }

    /// <summary>Continues after the last returned key while preserving the original count and age reference.</summary>
    private InspectionPage<T> Page<T>(IEnumerable<T> rows, Func<T, string> key, Snapshot view, int limit)
    {
        var match = rows.OrderBy(key, StringComparer.Ordinal).ToArray();
        var result = match.Where(r => string.CompareOrdinal(key(r), view.After) > 0).Take(limit + 1).ToArray();
        string? next = result.Length > limit
            ? cursors.Seal(new(view.Coverage.AsOfUtc, key(result[limit - 1])), view.Binding) : null;
        return new(result.Take(limit).ToArray(), match.Length, view.Coverage, next);
    }
}
