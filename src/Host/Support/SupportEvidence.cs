using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Http;
using RequestProcessing.Core.Workflow.Inspection;

namespace RequestProcessing.Host.Support;

/// <summary>Builds a read-only reader for one trusted instant and one synthetic placement.</summary>
internal static class SupportEvidence
{
    /// <summary>Installs a private sample grant, evidence source and cursor key for one board view.</summary>
    /// <param name="profile">The startup selection of full, limited, incomplete or unavailable evidence.</param>
    /// <param name="reconciled">Selects the later observation after owner confirmation.</param>
    /// <returns>The existing inspection API over the selected immutable snapshot.</returns>
    internal static WorkflowInspectionApi Create(string profile, bool reconciled)
    {
        if (profile is not ("full" or "limited" or "incomplete" or "unavailable"))
        {
            throw new ArgumentOutOfRangeException(nameof(profile));
        }
        var diagnostics = profile != "limited";
        var grant = new InspectionGrant(new("sample", "portal"), "east", new("review", 6),
            "owner", "support", 1, "public", "review", Diagnostics: diagnostics, Correlation: diagnostics,
            TerminalLabels: diagnostics, ShowPlacement: diagnostics, ShowOperations: diagnostics);
        var asOf = reconciled ? At(16) : At(15, 10);
        var observed = asOf.AddSeconds(-2);
        var slice = profile == "unavailable"
            ? new InspectionSlice([], observed, Partial: true, Stale: true, Available: false)
            : Capture(grant, observed, profile == "incomplete");
        var source = new Snapshot(asOf, grant, slice);
        return new(new WorkflowReader(source, _ => Task.FromResult<InspectionGrant?>(grant),
            RandomNumberGenerator.GetBytes(32), source));
    }

    private static DateTimeOffset At(int minute, int second = 0) => new(2026, 12, 14, 8, minute, second, TimeSpan.Zero);

    private static InspectionSlice Capture(InspectionGrant grant, DateTimeOffset observed, bool incomplete)
    {
        var review = ReadReview(grant, observed);
        var latest = review.Observations[^1].AtUtc;
        var through = incomplete ? latest.AddMinutes(-1) : latest;
        if (incomplete)
        {
            // Keep the source high-water sequence. The reader can only confirm the earlier prefix.
            review = review with
            {
                Observations = review.Observations.Where(o => o.AtUtc <= through).ToArray()
            };
        }
        return new([review, .. Peers(grant)], observed, Partial: incomplete, Stale: incomplete,
            LatestSourceUtc: latest, ProjectedThroughUtc: through);
    }

    // Consume the original trace and issue evidence, never the fixture's expected query results.
    private static RunEvidence ReadReview(InspectionGrant grant, DateTimeOffset observed)
    {
        using var stream = typeof(SupportEvidence).Assembly.GetManifestResourceStream("Support.inspection.json")
            ?? throw new InvalidDataException();
        using var document = JsonDocument.Parse(stream);
        var data = document.RootElement;
        var run = data.GetProperty("runs").EnumerateArray().Single(r => Text(r, "runId") == "R-17" &&
            r.GetProperty("placementGeneration").GetInt64() == grant.Placement.Generation);
        var issue = run.GetProperty("issues")[0];
        var operation = Text(issue, "operationId")!;
        var origin = $"v{issue.GetProperty("visit").GetInt32()}";
        var observations = new List<RunObservation>();
        foreach (var row in run.GetProperty("observations").EnumerateArray())
        {
            var at = row.GetProperty("at").GetDateTimeOffset();
            if (at > observed)
            {
                break;
            }
            var sequence = row.GetProperty("sequence").GetInt32();
            var visit = row.GetProperty("visit").GetInt32();
            var status = Text(row, "status")!;
            var work = Text(row, "operationId");
            var terminal = status == "completed";
            IssueEvidence? incident = null;
            foreach (var change in issue.GetProperty("history").EnumerateArray()
                .Where(c => c.GetProperty("sequence").GetInt32() == sequence))
            {
                incident = new(Text(issue, "issueId")!, Text(issue, "code")!, operation, Text(change, "evidence"), origin);
            }
            AttemptEvidence? attempt = status switch
            {
                "running" => new(work!, "A-17Q", 1, 1, "routing@1", "reserved", "initial"),
                "awaiting" when work == operation => new(operation, "A-17D", 1, 1, "decision@1", "reserved", "initial"),
                "blocked" => new(operation, "A-17D", 1, 1, "decision@1", "decision", "unknown-effect"),
                "completed" when incident?.Resolution == "owner-receipt" =>
                    new(operation, "A-17D", 1, 1, "decision@1", "resolved", "owner-receipt", OriginVisitId: origin),
                _ => null
            };
            observations.Add(new($"R-17.{sequence}", sequence, row.GetProperty("runRevision").GetInt64(), at,
                $"v{visit}", visit, Text(row, "node")!,
                terminal ? [] : [new(work ?? "review", status, Text(row, "waitKind"), OperationId: work)],
                terminal, Text(row, "taskId"), attempt, incident));
        }
        return new(grant.Scope, grant.Tenant, grant.Placement, grant.Owner, "public", Text(data, "purpose")!,
            "R-17", Text(data, "definitionId")!, Text(data, "release")!, Text(data, "machine")!,
            observations[0].AtUtc, observations.Count, observations.AsReadOnly(), Text(issue, "correlationId"));

        static string? Text(JsonElement item, string key) => item.TryGetProperty(key, out var value) ? value.GetString() : null;
    }

    private static IEnumerable<RunEvidence> Peers(InspectionGrant grant)
    {
        RunEvidence Run(int id, params RunObservation[] facts) =>
            new(grant.Scope, grant.Tenant, grant.Placement, grant.Owner, "public", "review", $"R-{id}",
                "sample.review", "sample.review@1", "sample.machine@1", facts[0].AtUtc, facts.Length, facts, $"C-{id}");

        // Two distinct untimed waits share a status instant, exercising the page tie-breaker.
        foreach (var id in new[] { 21, 27 })
        {
            yield return Run(id, new RunObservation($"R-{id}.1", 1, 1, At(1), "v1", 1, "review",
                [new("review", "awaiting", "human")], TaskId: $"T-{id}"));
        }

        var send = new AttemptEvidence("D-20", "A-20", 1, 1, "decision@1", "reserved", "initial");
        yield return Run(20,
            new("R-20.1", 1, 1, At(4), "v1", 1, "confirm",
                [new("decision", "awaiting", "operation", OperationId: "D-20")], Attempt: send),
            new("R-20.2", 2, 1, At(5), "v1", 1, "confirm",
                [new("lookup", "blocked", "operation", At(14), "D-20")],
                Attempt: send with
                {
                    Stage = "probe",
                    Code = "receipt-query",
                    Probe = 1
                },
                Issue: new("E-20", "decision.uncertain", "D-20")));

        yield return Run(22, DisputedReceipt());
        yield return Run(23, new RunObservation("R-23.1", 1, 1, At(9), "v1", 1, "routing", [new("route", "queued")]));
        yield return Run(24, new RunObservation("R-24.1", 1, 1, At(10), "v1", 1, "routing",
            [new("route", "running", OperationId: "Q-24")], Attempt: new("Q-24", "A-24", 1, 2, "routing@1", "reserved", "initial")));

        foreach (var id in new[] { 25, 26 })
        {
            var operation = $"Q-{id}";
            var first = new AttemptEvidence(operation, $"A-{id}.1", 1, 2, "routing@1", "reserved", "initial");
            var due = id == 25 ? At(17) : At(13);
            var facts = new List<RunObservation>
            {
                new($"R-{id}.1", 1, 1, At(11), "v1", 1, "routing",
                    [new("route", "running", OperationId: operation)], Attempt: first),
                new($"R-{id}.2", 2, 1, At(11, 5), "v1", 1, "routing",
                    [new("route", "retrying", DueUtc: due, OperationId: operation)],
                    Attempt: first with { Stage = "decision", Code = "retry-scheduled", DueUtc = due },
                    Issue: new($"E-{id}", "delivery.transient", operation))
            };
            if (id == 26)
            {
                var second = first with
                {
                    AttemptId = "A-26.2",
                    Number = 2,
                    Code = "retry"
                };
                facts.Add(new("R-26.3", 3, 1, due, "v1", 1, "routing",
                    [new("route", "running", OperationId: operation)], Attempt: second));
                facts.Add(new("R-26.4", 4, 1, At(13, 30), "v1", 1, "routing",
                    [new("route", "failed", OperationId: operation)],
                    Attempt: second with
                    {
                        Stage = "decision",
                        Code = "attempt-exhausted"
                    },
                    Issue: new("E-26", "operation.exhausted", operation)));
            }
            yield return Run(id, facts.ToArray());
        }
    }

    // A late dispute belongs to the original operation, even after its result advanced the provider.
    private static RunObservation[] DisputedReceipt()
    {
        RunObservation Event(int n, string stage, string code, string status, string? receipt = null)
        {
            var terminal = status == "completed";
            return new($"R-22.{n}", n, terminal ? 2 : 1, At(2, n), terminal ? "v2" : "v1",
                terminal ? 2 : 1, terminal ? "done" : "confirm",
                terminal ? [] : [new("decision", status, status == "awaiting" ? "operation" : null, OperationId: "D-22")],
                terminal, Attempt: new("D-22", "A-22", 1, 1, "decision@1", stage, code, n >= 3 ? 1 : 0,
                    Receipt: receipt, OriginVisitId: "v1"),
                Issue: stage == "conflict" ? new("E-22", "result.conflict", "D-22", OriginVisitId: "v1") : null,
                ExitReason: stage == "applied" ? "result" : null);
        }
        return
        [
            Event(1, "reserved", "initial", "running"),
            Event(2, "redelivery", "awaiting-result", "awaiting"),
            Event(3, "probe", "receipt-query", "running"),
            Event(4, "resolved", "owner-receipt", "queued", "ref-22"),
            Event(5, "wake", "owner-receipt", "queued"),
            Event(6, "applied", "applied", "completed"),
            Event(7, "conflict", "result-conflict", "completed", "ref-22b")
        ];
    }

    /// <summary>Supplies the same authorized observations on every page.</summary>
    /// <param name="asOf">Fixed synthetic clock.</param>
    /// <param name="expected">The only grant for this installation.</param>
    /// <param name="slice">Captured observation and source positions.</param>
    private sealed class Snapshot(DateTimeOffset asOf, InspectionGrant expected, InspectionSlice slice)
        : TimeProvider, IInspectionSource
    {
        /// <summary>Evaluates all ages against the selected synthetic instant.</summary>
        /// <returns>The selected UTC instant.</returns>
        public override DateTimeOffset GetUtcNow() => asOf;

        /// <summary>Reads the immutable partition without admitting caller-selected scope.</summary>
        /// <param name="grant">Current host grant.</param>
        /// <param name="cancellationToken">Caller cancellation.</param>
        /// <returns>The captured sample and its original coverage.</returns>
        public Task<InspectionSlice> ReadAsync(InspectionGrant grant, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (grant != expected)
            {
                throw new UnauthorizedAccessException();
            }
            return Task.FromResult(slice);
        }
    }
}
