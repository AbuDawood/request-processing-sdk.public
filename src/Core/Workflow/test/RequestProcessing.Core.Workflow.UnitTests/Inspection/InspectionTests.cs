using System.Security.Cryptography;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Inspection;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Inspection;

/// <summary>Exercises replay and current authority with the versioned support examples.</summary>
public sealed class InspectionTests
{
    /// <summary>Evaluates every published as-of query with the original source timestamps.</summary>
    [Fact]
    public async Task ContractQueriesKeepSeparateStatusAndWaitClocks()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "cases", "inspection.json");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var data = document.RootElement;
        var queries = data.GetProperty("expectedQueries");
        Assert.Equal(9, queries.GetArrayLength());
        foreach (var query in queries.EnumerateArray())
        {
            var asOf = query.GetProperty("asOf").GetDateTimeOffset();
            var runs = data.GetProperty("runs").EnumerateArray().Select(r => Case(data, r, asOf))
                .Where(r => r.Observations.Count > 0).ToArray();
            var filter = new RunFilter(Status: Text(query, "status"), WaitKind: Text(query, "waitKind"),
                WaitLongerThan: query.TryGetProperty("waitLongerThanSeconds", out var wait) ? TimeSpan.FromSeconds(wait.GetInt32()) : null,
                HasOpenIssue: query.TryGetProperty("hasOpenIssue", out var issue) ? issue.GetBoolean() : null);
            var result = new List<RunSummary>();
            foreach (var row in runs)
            {
                var host = new InspectionHost { Now = asOf, Grant = InspectionHost.Full with { Placement = row.Placement } };
                host.Source = new([row], asOf);
                var page = await host.Reader.ListRunsAsync(filter);
                Assert.False(page.Coverage.Partial);
                result.AddRange(page.Items);
            }
            Assert.Equal(query.GetProperty("runs").EnumerateArray().Select(r => r.GetString()), result.Select(r => r.RunId));
            if (query.TryGetProperty("expectedWaitAgeSeconds", out var seconds))
            {
                var summary = Assert.Single(result);
                Assert.Equal(TimeSpan.FromSeconds(seconds.GetInt32()), asOf - summary.WaitSinceUtc);
                Assert.Equal(TimeSpan.FromSeconds(query.GetProperty("expectedStatusAgeSeconds").GetInt32()), asOf - summary.StatusSinceUtc);
            }
        }
    }

    /// <summary>Builds verified snapshots from the public trace, independently of the expected query results.</summary>
    private static RunEvidence Case(JsonElement data, JsonElement run, DateTimeOffset asOf)
    {
        var id = run.GetProperty("runId").GetString()!;
        var issues = run.GetProperty("issues")[0];
        var observations = new List<RunObservation>();
        foreach (var e in run.GetProperty("observations").EnumerateArray())
        {
            var at = e.GetProperty("at").GetDateTimeOffset();
            if (at > asOf)
            {
                continue;
            }
            int seq = e.GetProperty("sequence").GetInt32();
            int visit = e.GetProperty("visit").GetInt32();
            string status = Text(e, "status")!;
            string? operation = Text(e, "operationId");
            string? kind = Text(e, "waitKind");
            var due = e.TryGetProperty("nextRetryAt", out var retry) ? retry.GetDateTimeOffset() : (DateTimeOffset?)null;
            IssueEvidence? incident = null;
            foreach (var change in issues.GetProperty("history").EnumerateArray().Where(c => c.GetProperty("sequence").GetInt32() == seq))
            {
                incident = new(Text(issues, "issueId")!, Text(change, "code") ?? Text(issues, "code")!,
                    Text(issues, "operationId"), Text(change, "evidence"), "v" + issues.GetProperty("visit").GetInt32());
            }
            observations.Add(new("e" + seq, seq, e.GetProperty("runRevision").GetInt64(), at, "v" + visit, visit,
                Text(e, "node")!, status == "completed" ? [] : [new(operation ?? "review", status, kind, due, operation)],
                status == "completed", Text(e, "taskId"), Issue: incident));
        }
        return InspectionHost.Evidence(id, observations.ToArray()) with
        {
            Placement = new("test", run.GetProperty("placementGeneration").GetInt64()),
            AcceptedUtc = run.GetProperty("observations")[0].GetProperty("at").GetDateTimeOffset(),
            Definition = Text(data, "definitionId")!,
            Release = Text(data, "release")!,
            Machine = Text(data, "machine")!
        };
    }

    /// <summary>Reads an optional fixture string.</summary>
    private static string? Text(JsonElement item, string key) => item.TryGetProperty(key, out var value) ? value.GetString() : null;

    /// <summary>Confirms intake has no invented visit, and only committed obligations select status.</summary>
    [Fact]
    public async Task RequiredPriorityAndTimerAgeAreIndependent()
    {
        var host = new InspectionHost();
        string[] priority = ["blocked", "failed", "retrying", "running", "queued", "awaiting"];
        host.Set(InspectionHost.Evidence("intake"));
        var pending = Assert.Single((await host.Reader.ListRunsAsync()).Items);
        Assert.Equal("intake", pending.Status);
        Assert.Equal(0, pending.Visit);
        Assert.Null(pending.StartedUtc);
        for (int i = 0; i < priority.Length; i++)
        {
            var obligations = priority.Skip(i).Reverse().Select(s => new RunObligation(s, s, s == "awaiting" ? "timer" : null,
                s is "retrying" or "awaiting" ? InspectionHost.Start.AddSeconds(30) : null)).ToList();
            obligations.Add(new("notice", "failed", Required: false));
            host.Set(InspectionHost.Evidence("first", InspectionHost.Fact(1) with
            {
                Obligations = obligations,
                Issue = new("warning", "dependency.missing")
            }));
            var detail = await host.Reader.InspectRunAsync("first");
            Assert.Equal(priority[i], detail!.Summary.Status);
            Assert.Equal(obligations.Count, detail.Obligations.Count);
            Assert.True(detail.Summary.Overdue);
            Assert.Equal(1, detail.Summary.OpenIssues);
        }
    }

    /// <summary>Checks missing tails, reordered facts, changed receipts and completion with a late dispute.</summary>
    [Fact]
    public async Task ReplayOnlyTrustsTheContiguousPrefix()
    {
        var host = new InspectionHost();
        var first = InspectionHost.Fact(1);
        var blocked = InspectionHost.Fact(2) with
        {
            Obligations = [new("pending", "blocked", OperationId: "op")],
            Issue = new("E1", "decision.uncertain", "op")
        };
        var terminal = new RunObservation("terminal", 3, 2, InspectionHost.Start.AddSeconds(3), "second", 2,
            "rejected", [], true, Issue: new("E1", "decision.uncertain", "op", "owner-receipt", "v1"));
        var dispute = terminal with
        {
            EventId = "late",
            Sequence = 4,
            AtUtc = terminal.AtUtc.AddMinutes(1),
            Issue = new("E2", "result.conflict", "op", OriginVisitId: "v1"),
            Attempt = new("op", "a", 1, 1, "v1", "conflict", "result-conflict", OriginVisitId: "v1")
        };
        var full = InspectionHost.Evidence("R", dispute, terminal, first, blocked, first) with
        {
            HighWater = 4
        };
        host.Set(full);
        var detail = await host.Reader.InspectRunAsync("R");
        Assert.False(detail!.Coverage.Stale);
        Assert.Equal("completed", detail.Summary.Status);
        Assert.Equal(terminal.AtUtc, detail.Summary.CompletedUtc);
        Assert.Equal(terminal.AtUtc, detail.Visits.Last().ExitedUtc);
        var original = await host.Reader.InspectVisitAsync("R", "v1");
        Assert.Equal(2, original!.Issues.Count);
        Assert.Equal("conflict", Assert.Single(original.Attempts).Stage);
        Assert.Equal(terminal.AtUtc, original.Issues.Single(i => i.Id == "E1").ResolvedUtc);
        Assert.Null(original.Issues.Single(i => i.Id == "E2").ResolvedUtc);
        foreach (RunObservation[] broken in new RunObservation[][]
        {
            [first, terminal], [first], [first, blocked, blocked with { Node = "forged" }],
            [first, blocked with { EventId = first.EventId }], [first, blocked with { VisitId = "counterfeit" }]
        })
        {
            host.Set(full with
            {
                Observations = broken
            });
            var page = await host.Reader.ListRunsAsync();
            Assert.True(page.Coverage.Stale);
            Assert.True(page.Coverage.Partial);
            Assert.Equal(1, Assert.Single(page.Items).Sequence);
        }
    }

    /// <summary>Refuses unknown resolution evidence without losing the verified open incident.</summary>
    [Fact]
    public async Task UnprovedResolutionKeepsTheIncidentOpen()
    {
        var host = new InspectionHost();
        var issue = new IssueEvidence("incident", "decision.uncertain");
        host.Set(InspectionHost.Evidence("R", InspectionHost.Fact(1) with
        {
            Issue = issue
        },
            InspectionHost.Fact(2) with
            {
                Issue = issue with
                {
                    Resolution = "unverified"
                }
            }));
        var result = await host.Reader.ListIssuesAsync("R");
        Assert.True(result.Coverage.Stale);
        Assert.True(result.Coverage.Partial);
        Assert.Null(Assert.Single(result.Items).ResolvedUtc);
        Assert.Equal(1, Assert.Single((await host.Reader.ListRunsAsync()).Items).OpenIssues);
    }

    /// <summary>Distinguishes retry scheduling, actual invocation, lookup and the lifetime of an incident.</summary>
    [Fact]
    public async Task AttemptAndIssueNavigationPreserveEachClock()
    {
        var host = new InspectionHost();
        var retry = InspectionHost.Start.AddSeconds(7);
        var one = InspectionHost.Fact(1) with
        {
            Attempt = new("O", "A", 1, 2, "rule@1", "reserved", "initial")
        };
        var two = InspectionHost.Fact(2) with
        {
            Obligations = [new("retry", "retrying", DueUtc: retry, OperationId: "O")],
            Attempt = one.Attempt with
            {
                Stage = "decision",
                Code = "retry-scheduled",
                DueUtc = retry
            },
            Issue = new("E", "delivery.transient", "O")
        };
        var three = InspectionHost.Fact(3) with
        {
            AtUtc = retry,
            Attempt = new("O", "B", 2, 2, "rule@1", "reserved", "retry")
        };
        var four = InspectionHost.Fact(4) with
        {
            AtUtc = retry.AddSeconds(1),
            Attempt = three.Attempt with
            {
                Stage = "probe",
                Code = "receipt-query",
                Probe = 1
            },
            Issue = new("E", "decision.uncertain", "O")
        };
        var five = InspectionHost.Fact(5) with
        {
            AtUtc = retry.AddSeconds(2),
            Attempt = three.Attempt with
            {
                Stage = "resolved",
                Code = "owner-receipt",
                Receipt = "ref-2"
            },
            Issue = new("E", "decision.uncertain", "O", "owner-receipt")
        };
        host.Set(InspectionHost.Evidence("R", one, two));
        Assert.All((await host.Reader.ListAttemptsAsync("R", "O")).Items, a => Assert.Equal(1, a.Number));
        host.Set(InspectionHost.Evidence("R", one, two, three, four, five));
        var attempts = await host.Reader.ListAttemptsAsync("R", "O", 3);
        Assert.Equal(5, attempts.Total);
        Assert.Equal(new[] { 1, 1, 2 }, attempts.Items.Select(a => a.Number));
        var next = await host.Reader.ListAttemptsAsync("R", "O", 3, attempts.Next);
        Assert.Equal(1, next.Items[0].Probe);
        Assert.Equal("ref-2", next.Items[1].Receipt);
        await Assert.ThrowsAsync<InspectionFailure>(() => host.Reader.ListIssuesAsync("R", limit: 3, cursor: attempts.Next));
        var issue = Assert.Single((await host.Reader.ListIssuesAsync("R", "v1", "E")).Items);
        Assert.Equal(2, issue.Count);
        Assert.Equal(two.AtUtc, issue.FirstUtc);
        Assert.Equal(four.AtUtc, issue.LastUtc);
        Assert.Equal(five.AtUtc, issue.ResolvedUtc);
        Assert.Equal(new[] { "opened", "updated", "resolved" }, issue.History.Select(e => e.Event));
        Assert.Equal(0, (await host.Reader.ListRunsAsync(new(HasOpenIssue: true))).Total);
    }

    /// <summary>Tracks the reserved read and original incident under changing diagnostic permissions.</summary>
    [Fact]
    public async Task ManualReadResolvesTheOriginalIssueWithinTheSameBudget()
    {
        var host = new InspectionHost();
        var failed = new IssueEvidence("E", "operation.exhausted", "O");
        static RunObservation Row(int sequence, int number, string stage, string code, string status,
            IssueEvidence? issue = null)
        {
            DateTimeOffset? due = status == "retrying" ? InspectionHost.Start.AddSeconds(3) : null;
            return InspectionHost.Fact(sequence) with
            {
                Obligations = [new("entry", status, status == "awaiting" ? "operation" : null, due, "O")],
                Attempt = new("O", "A" + number, number, 3, "rule@4", stage, code, DueUtc: due,
                    Receipt: stage == "resolved" ? "receipt-1" : null, OriginVisitId: "v1"),
                Issue = issue
            };
        }
        var resolved = failed with
        {
            Resolution = "owner-receipt"
        };
        host.Set(InspectionHost.Evidence("R",
            Row(1, 1, "reserved", "initial", "awaiting"),
            Row(2, 1, "decision", "retry-scheduled", "retrying", new("E", "delivery.transient", "O")),
            Row(3, 2, "reserved", "retry", "awaiting"),
            Row(4, 2, "decision", "attempt-exhausted", "failed", failed),
            Row(5, 3, "reserved", "manual-read", "running"),
            Row(6, 3, "resolved", "owner-receipt", "queued", resolved)));
        var page = await host.Reader.ListAttemptsAsync("R", "O");
        Assert.False(page.Coverage.Partial);
        Assert.Equal(new[] { 1, 1, 2, 2, 3, 3 }, page.Items.Select(a => a.Number));
        Assert.All(page.Items, a => Assert.Equal(3, a.Limit));
        Assert.Equal("manual-read", page.Items[4].Code);
        Assert.Equal(page.Items[4].AttemptId, page.Items[5].AttemptId);
        var issue = Assert.Single((await host.Reader.ListIssuesAsync("R")).Items);
        Assert.Equal("operation.exhausted", issue.Code);
        Assert.Equal(page.Items[5].AtUtc, issue.ResolvedUtc);
        Assert.Equal("owner-receipt", issue.History[^1].Resolution);
        Assert.Equal(0, (await host.Reader.ListRunsAsync(new(HasOpenIssue: true))).Total);

        host.Grant = InspectionHost.Full with
        {
            Diagnostics = false,
            PermissionRevision = 2
        };
        var restricted = await host.Reader.ListAttemptsAsync("R", "O");
        Assert.Equal(page.Items.Select(a => a with { Code = null }), restricted.Items);
        await Assert.ThrowsAsync<InspectionFailure>(() => host.Reader.ListIssuesAsync("R"));
    }

    /// <summary>Rejects duplicate measurements, redefined totals and fabricated visits without changing progress.</summary>
    [Fact]
    public async Task LoopsAndMeasurementRequireFreshEvidence()
    {
        var host = new InspectionHost();
        var one = InspectionHost.Fact(1) with
        {
            Progress = new("O", "count@1", "records", 1, 40, 100)
        };
        var two = InspectionHost.Fact(2) with
        {
            Progress = one.Progress with
            {
                Sequence = 2,
                Value = 100
            }
        };
        var loop = InspectionHost.Fact(3) with
        {
            Revision = 2,
            VisitId = "v2",
            Visit = 2
        };
        host.Set(InspectionHost.Evidence("R", one, two, loop));
        var result = await host.Reader.InspectRunAsync("R");
        Assert.Equal(2, result!.Visits.Count);
        Assert.Equal(100, Assert.Single(result.Visits[0].Progress).Value);
        Assert.Equal(loop.AtUtc, result.Summary.StatusSinceUtc);
        Assert.Null(result.Summary.CompletedUtc);
        Assert.Equal(result.Visits[0].Node, result.Visits[1].Node);
        foreach (var change in new[] { one.Progress, two.Progress with { Value = 39 }, two.Progress with { Total = 200 },
            two.Progress with { Value = 101 }, two.Progress with { Unit = "bytes" } })
        {
            host.Set(InspectionHost.Evidence("R", one, two with
            {
                Progress = change
            }));
            var broken = (await host.Reader.InspectRunAsync("R"))!;
            Assert.True(broken.Coverage.Stale);
            Assert.Equal(one.AtUtc, broken.Summary.LastProgressUtc);
        }
    }

    /// <summary>Rechecks authority, page identity, snapshot and expiry on every navigation.</summary>
    [Fact]
    public async Task NavigationIsScopedAndExpires()
    {
        var host = new InspectionHost();
        var a = InspectionHost.Evidence("A", InspectionHost.Fact(1));
        var b = a with
        {
            RunId = "B"
        };
        var c = a with
        {
            RunId = "C"
        };
        host.Set(c, b, a, a with
        {
            RunId = "D",
            Owner = "other"
        }, a with
        {
            RunId = "E",
            Tenant = null
        },
            a with
            {
                RunId = "F",
                Placement = new("other", 1)
            }, a with
            {
                RunId = "G",
                Placement = new("test", 2)
            },
            a with
            {
                RunId = "H",
                Scope = new("elsewhere", "sdk")
            }, a with
            {
                RunId = "I",
                Release = "other@2"
            },
            a with
            {
                RunId = "J",
                Purpose = "else"
            }, a with
            {
                RunId = "K",
                SubjectNamespace = "private"
            });
        host.Grant = host.Grant! with
        {
            Purpose = a.Purpose,
            SubjectNamespace = a.SubjectNamespace,
            Release = a.Release
        };
        host.Source = host.Source with
        {
            Backlog = 23,
            OldestReadyUtc = InspectionHost.Start
        };
        var first = await host.Reader.ListRunsAsync(limit: 2);
        Assert.Equal(0, first.Coverage.Health.Backlog);
        Assert.Null(first.Coverage.Health.ReadyAge);
        Assert.Equal(3, first.Total);
        Assert.Equal(new[] { "A", "B" }, first.Items.Select(r => r.RunId));
        Assert.Null(await host.Reader.InspectRunAsync("H"));
        var next = Assert.IsType<string>(first.Next);
        host.Now = host.Now.AddSeconds(3);
        var page = await host.Reader.ListRunsAsync(limit: 2, cursor: next);
        Assert.Equal("C", Assert.Single(page.Items).RunId);
        Assert.Equal(first.Coverage.AsOfUtc, page.Coverage.AsOfUtc);
        Assert.Null(page.Next);
        Task<InspectionPage<RunSummary>> Continue() => host.Reader.ListRunsAsync(limit: 2, cursor: next);
        await Assert.ThrowsAsync<InspectionFailure>(() => host.Reader.ListRunsAsync(new(Status: "awaiting"), 2, next));
        await Assert.ThrowsAsync<InspectionFailure>(() => host.Reader.ListRunsAsync(limit: 2, cursor: next + "x"));
        await Assert.ThrowsAsync<InspectionFailure>(() => host.Reader.ListRunsAsync(limit: 101));
        host.Grant = host.Grant with
        {
            PermissionRevision = 2
        };
        await Assert.ThrowsAsync<InspectionFailure>(Continue);
        host.Grant = host.Grant with
        {
            PermissionRevision = 1
        };
        host.Set(a, b);
        await Assert.ThrowsAsync<InspectionFailure>(Continue);
        host.Set(a, b, c);
        host.Now = host.Now.AddMinutes(5);
        await Assert.ThrowsAsync<InspectionFailure>(Continue);
        host.OnRead = () => host.Grant = null;
        await Assert.ThrowsAsync<InspectionFailure>(() => host.Reader.InspectVisitAsync("A", "v1"));
        await Assert.ThrowsAsync<InspectionFailure>(() => host.Reader.ListRunsAsync());
    }
}

/// <summary>Acts as an authenticated host and a read-only source with a controllable observation clock.</summary>
internal sealed class InspectionHost : TimeProvider, IInspectionSource
{
    /// <summary>Original admission and timeline baseline.</summary>
    internal static readonly DateTimeOffset Start = new(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);

    /// <summary>Independent synthetic caller permissions.</summary>
    internal static InspectionGrant Full
    {
        get;
    } = new(new("test", "sdk"), "east", new("test", 1), "owner", "support", 1,
        Diagnostics: true, Correlation: true, ShowOperations: true, ShowPlacement: true, TerminalLabels: true);

    /// <summary>Sets up a caller-specific reader under a random key.</summary>
    internal InspectionHost()
    {
        Reader = new(this, _ => Task.FromResult<InspectionGrant?>(Grant), RandomNumberGenerator.GetBytes(32), this);
    }

    /// <summary>Gets the reader under test.</summary>
    internal WorkflowReader Reader
    {
        get;
    }

    /// <summary>Gets or replaces the current permission.</summary>
    internal InspectionGrant? Grant { get; set; } = Full;

    /// <summary>Gets or changes the host time.</summary>
    internal DateTimeOffset Now { get; set; } = Start.AddHours(1);

    /// <summary>Gets or replaces the observed slice.</summary>
    internal InspectionSlice Source { get; set; } = new([], Start);

    /// <summary>Allows a permission change during a read.</summary>
    internal Action? OnRead
    {
        get; set;
    }

    /// <summary>Returns the controlled time.</summary>
    public override DateTimeOffset GetUtcNow() => Now;

    /// <summary>Reads synthetic evidence without a command interface.</summary>
    public Task<InspectionSlice> ReadAsync(InspectionGrant grant, CancellationToken cancellationToken)
    {
        OnRead?.Invoke();
        return Task.FromResult(Source);
    }

    /// <summary>Replaces the source while preserving the authorization context.</summary>
    internal void Set(params RunEvidence[] runs) => Source = new(runs, Now);

    /// <summary>Builds an admitted run in the authorized placement.</summary>
    internal static RunEvidence Evidence(string id, params RunObservation[] facts) =>
        new(Full.Scope, Full.Tenant, Full.Placement, Full.Owner, "public", "review", id, "sample", "sample@1", "machine@1",
            Start, facts.Length, facts, "trace-17");

    /// <summary>Builds a confirmed occurrence in a synthetic review.</summary>
    internal static RunObservation Fact(int sequence) => new("e" + sequence, sequence, 1, Start.AddSeconds(sequence), "v1",
        1, "review", [new("review", "awaiting", "human")]);
}
