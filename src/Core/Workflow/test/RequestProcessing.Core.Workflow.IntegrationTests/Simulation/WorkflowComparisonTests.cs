using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.Timers;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Compares only committed private engine observations with the independently authored study.</summary>
public sealed class WorkflowComparisonTests
{
    /// <summary>Verifies native re-entry, terminal evidence and representation-independent input identity.</summary>
    /// <returns>Completion after all four private hosts stop.</returns>
    [Fact]
    public async Task ArticleTracesCompareObservedVisitsAndAppliedEdges()
    {
        var compiler = new WorkflowCompiler();
        var first = compiler.Compile(ArticleFixture.Source("json"), "json");
        var next = compiler.Compile(Fixture("publication-v2.json"), "json");
        string[] inputs = ["accept", "submit", "revise", "submit", "accept"];
        var result = await WorkflowComparison.CompareAsync(first, next, inputs);
        Assert.Equal(3, result.FirstDifference);
        Assert.Equal("draft", result.Before.Samples[3].State);
        Assert.Equal("editing", result.After.Samples[3].State);
        foreach (var run in new[] { result.Before, result.After })
        {
            Assert.Equal(SimulationStatus.Completed, run.Native.Status);
            Assert.Equal("unhandled", run.Samples[1].Disposition);
            Assert.Null(run.Samples[1].Signal);
            Assert.Equal(run.Samples[0].VisitId, run.Samples[1].VisitId);
            Assert.Equal("review", run.Samples[3].FromState);
            Assert.Equal("revise", run.Samples[3].Signal);
            Assert.Equal("/machine/states/review/when/revise", run.Samples[3].SourcePath);
            Assert.Equal("published", run.Samples[^1].State);
            Assert.Equal(5, run.Samples[^1].Visit);
            Assert.Equal("completed", run.Samples[^1].Checkpoint);
        }
        var same = await WorkflowComparison.CompareAsync(first, compiler.Compile(ArticleFixture.Source("yaml"), "yaml"), inputs);
        Assert.Null(same.FirstDifference);
        Assert.NotEqual(same.Before.Samples[0].VisitId, same.After.Samples[0].VisitId);
        Assert.Equal(result.ScenarioDigest, same.ScenarioDigest);
        Assert.Matches("^[0-9a-f]{64}$", same.ScenarioDigest);
    }

    /// <summary>Rejects an invalid candidate before starting and withholds equivalence on observation timeout.</summary>
    /// <returns>Completion after the timed-out hosts close.</returns>
    [Fact]
    public async Task InvalidOrUnobservedCompilationCannotSupplyComparisonEvidence()
    {
        var compiler = new WorkflowCompiler();
        var valid = compiler.Compile(ArticleFixture.Source("json"), "json");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            WorkflowComparison.CompareAsync(valid, compiler.Compile("{}", "json"), []));
        var timeout = await WorkflowComparison.CompareAsync(valid, valid, ["submit"], TimeSpan.Zero);
        Assert.Equal(SimulationStatus.Inconclusive, timeout.Before.Native.Status);
        Assert.Empty(timeout.After.Samples);
        Assert.Null(timeout.FirstDifference);
    }

    /// <summary>Runs the dated study without consulting its expected states until both native sessions finish.</summary>
    /// <returns>Completion after the due instants, clock samples and authority changes have been checked.</returns>
    [Fact]
    public async Task TimedReviewUsesObservedCheckpointsAtThirtyAndFortyEightHours()
    {
        using var study = JsonDocument.Parse(Fixture("definition-preview.study.json"));
        var script = ReadScript(study.RootElement);
        var first = Plan(3, "yaml");
        var second = Plan(4, "json");
        var result = await WorkflowComparison.CompareAsync(first, second, script);
        Assert.Equal(1, result.FirstDifference);
        Assert.NotEqual(result.Before.Native.Evidence.DefinitionId, result.After.Native.Evidence.DefinitionId);
        Assert.NotEqual(result.Before.Samples[0].VisitId, result.After.Samples[0].VisitId);
        var expected = study.RootElement.GetProperty("expected");
        CheckStudyRun(result.Before, first, expected[0], script);
        CheckStudyRun(result.After, second, expected[1], script);
    }

    /// <summary>Withholds equivalence and synthetic clocks when startup was cancelled or could not be observed.</summary>
    /// <returns>Completion after all interrupted rehearsals close.</returns>
    [Fact]
    public async Task MissingNativeObservationProvidesNoTimedEvidence()
    {
        using var study = JsonDocument.Parse(Fixture("definition-preview.study.json"));
        var script = ReadScript(study.RootElement);
        var plan = Plan(3, "yaml");
        var stopped = await WorkflowComparison.CompareAsync(plan, plan, script, TimeSpan.Zero);
        Assert.Equal(SimulationStatus.Inconclusive, stopped.Before.Native.Status);
        Assert.Empty(stopped.Before.Samples);
        Assert.Empty(stopped.After.Samples);
        Assert.Null(stopped.FirstDifference);
        var cancelled = await WorkflowComparison.CompareAsync(plan, plan, script,
            cancellationToken: new CancellationToken(canceled: true));
        Assert.Equal(SimulationStatus.Cancelled, cancelled.After.Native.Status);
        Assert.Empty(cancelled.Before.Samples);
        Assert.Empty(cancelled.After.Native.Observations);
        Assert.Null(cancelled.FirstDifference);
    }

    /// <summary>Checks both sides of the deadline, duplicate samples and absence of implicit access.</summary>
    /// <returns>Completion after no duplicate transfer has been found.</returns>
    [Fact]
    public async Task ClockBoundariesCannotDuplicateTransferOrGrantAccess()
    {
        using var study = JsonDocument.Parse(Fixture("definition-preview.study.json"));
        var source = ReadScript(study.RootElement);
        var due = source.RoundStartedAt.AddHours(24);
        var script = source with
        {
            Steps = [source.Steps[0], new(due.AddTicks(-1)), new(due), new(due), new(due.AddTicks(1))],
            Grants = []
        };
        var plan = Plan(3, "json");
        var result = await WorkflowComparison.CompareAsync(plan, plan, script);
        Assert.Null(result.FirstDifference);
        foreach (var run in new[] { result.Before, result.After })
        {
            Assert.Equal(SimulationStatus.Waiting, run.Native.Status);
            Assert.Equal(3, run.Native.Observations.Count);
            Assert.Equal(0, run.Samples[2].TransferIntents);
            Assert.Equal("primary", run.Samples[2].State);
            Assert.Equal("deadline", run.Samples[3].Signal);
            Assert.All(run.Samples.Skip(3), sample =>
            {
                Assert.Equal(run.Samples[3].VisitId, sample.VisitId);
                Assert.Equal(1, sample.TransferIntents);
            });
            Assert.All(run.Samples, sample => Assert.Null(sample.Actionable));
        }
        var mismatch = source with
        {
            Steps = [source.Steps[0] with { Slot = "escalate" }]
        };
        var refused = await WorkflowComparison.CompareAsync(plan, plan, mismatch);
        Assert.NotEqual(result.ScenarioDigest, refused.ScenarioDigest);
        Assert.Equal(SimulationStatus.Failed, refused.Before.Native.Status);
        Assert.Single(refused.Before.Native.Observations);
        Assert.Null(refused.FirstDifference);
        await Assert.ThrowsAsync<ArgumentException>(() => WorkflowComparison.CompareAsync(plan, plan,
            source with
            {
                Steps = [new(source.RoundStartedAt.AddTicks(-1))]
            }));
    }

    /// <summary>Checks a completed comparison against the independently stored expectations.</summary>
    /// <param name="run">Observed native checkpoints and scenario samples.</param>
    /// <param name="plan">Exact timed release selected before opening the host.</param>
    /// <param name="expected">Expected outcomes for the selected release.</param>
    /// <param name="script">Synthetic replies and clock inputs used in both runs.</param>
    internal static void CheckStudyRun(ComparedExecution run, VerifiedTimedPlan plan, JsonElement expected, TimedPreviewScript script)
    {
        Assert.Equal(SimulationStatus.Waiting, run.Native.Status);
        Assert.Equal(WorkflowCoreProvider.DeploymentFor(plan), run.Deployment);
        Assert.Equal(plan.Graph.Digest, run.Native.Evidence.ReleaseDigest);
        Assert.Equal(run.Deployment!.Executable.Id, run.Native.Evidence.DefinitionId);
        Assert.Equal(run.Deployment.Executable.Version, run.Native.Evidence.DefinitionVersion);
        Assert.Equal($"example.timed-review@{plan.Graph.ReleaseVersion}", expected.GetProperty("release").GetString());
        Assert.Equal(new[] { "routing", "primary", "transferring", "fallback" },
            run.Native.Observations.Select(x => x.State));
        Assert.Equal("route", run.Samples[0].PendingSlot);
        var transfer = Assert.Single(run.Samples, x => x.Signal == "deadline");
        Assert.Equal("primary", transfer.FromState);
        Assert.Equal("/machine/states/primary/timers/deadline", transfer.SourcePath);
        Assert.Equal(expected.GetProperty("deadline").GetDateTimeOffset(), transfer.AtUtc);
        Assert.Equal(transfer.AtUtc, transfer.DueUtc);
        Assert.Equal(script.RoundStartedAt, transfer.AnchorUtc);
        Assert.Equal("escalate", transfer.PendingSlot);
        Assert.Equal(1, run.Samples[1].AssignmentRevision);
        void Check(DateTimeOffset instant, string name)
        {
            var actual = Assert.Single(run.Samples, x => x.AtUtc == instant);
            var sample = expected.GetProperty(name);
            Assert.Equal(sample.GetProperty("state").GetString(), actual.State);
            Assert.Equal(sample.GetProperty("actionable").GetString(), actual.Actionable);
            Assert.Equal(sample.GetProperty("escalationIntents").GetInt32(), actual.TransferIntents);
            Assert.Equal("waiting", actual.Checkpoint);
            Assert.Equal(run.Native.Observations[actual.Visit - 1].VisitId, actual.VisitId);
        }
        Check(script.RoundStartedAt.AddHours(30), "at30h");
        Check(script.RoundStartedAt.AddHours(48), "at48h");
        Check(script.RoundStartedAt.AddHours(48).AddSeconds(5), "afterReply");
        Assert.Equal("transferApplied", run.Samples[^1].Signal);
        Assert.Equal(2, run.Samples[^1].AssignmentRevision);
        Assert.Null(run.Samples[^1].PendingSlot);
    }

    /// <summary>Freezes only scripted inputs and synthetic authority for the private hosts.</summary>
    /// <param name="source">Versioned authoring study.</param>
    /// <returns>Clock steps and grants independent of the expected results.</returns>
    internal static TimedPreviewScript ReadScript(JsonElement source)
    {
        var start = source.GetProperty("roundStartedAt").GetDateTimeOffset();
        var steps = source.GetProperty("inputs").EnumerateArray().Skip(1).Select(row =>
        {
            var at = row.GetProperty("at").GetDateTimeOffset();
            string Text(string name) => row.GetProperty(name).GetString()!;
            return Text("action") == "advanceClock" ? new TimedPreviewStep(at)
                : new TimedPreviewStep(at, Text("forSlot"), Text("fact"),
                    new(Text("assignmentRef"), row.GetProperty("assignmentRevision").GetInt64(), Text("targetType"),
                        Text("targetRef"), row.GetProperty("assignedAt").GetDateTimeOffset(), "scripted"));
        });
        return new(start, steps.ToImmutableArray(), [new("U-1", "U-1", ["approve"]), new("admin", "POOL-1", ["approve"])]);
    }

    private static string Fixture(string path) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", path));

    /// <summary>Prepares the selected synthetic review with its pinned capability catalogue.</summary>
    /// <param name="version">The release carrying the original 24 or 48 hour deadline.</param>
    /// <param name="format">Source fixture syntax.</param>
    /// <returns>The verified plan without a running host.</returns>
    internal static VerifiedTimedPlan Plan(int version, string format)
    {
        static CapabilityRef Pin(string id, int revision = 1) => new(id, revision, new string('c', 64));
        static WorkflowDataContract<string> Schema(string id, WorkflowDataRole role) =>
            new(id, 1, role, [], _ => new Dictionary<string, object?>(), _ => string.Empty);
        var route = new ReleaseRouteKey(new("test", "portal"), "example.timed-review", "review", "standard");
        var pool = Pin("example.example-admins");
        List<SlotApproval> slots = [];
        void Bind(string slot, string service, string mode, params string[] outcomes)
        {
            var contract = new ServiceContract("review." + slot, 2, mode, Schema("args", WorkflowDataRole.OperationInput),
                outcomes.ToDictionary(name => name, _ => (WorkflowDataContract)Schema("result", WorkflowDataRole.OperationResult)));
            slots.Add(new(contract, new(slot, Pin(service, 2), slot == "route" ? [new("poolPolicy", pool)] : [])));
        }
        Bind("route", "example.route-example", "entry", "primaryAssigned", "fallbackAssigned");
        Bind("access", "example.authorize-example", "authorize", "allowed", "denied", "unavailable");
        Bind("decide", "example-owner.decide-example", "interactive", "ownerApproved", "ownerRejected", "ownerReturned");
        Bind("escalate", "example.transfer-overdue", "background", "transferApplied", "transferSuperseded", "transferDeferred");
        var profile = new BindingProfile("review", 1, route, slots);
        var selection = new SelectionRule("review", 1, route, new(route.Coordinate, version), profile.Reference);
        var bindings = new BindingPlan("host", 1, profile, selection,
            slots.ToDictionary(x => x.Allowed.Slot, x => x.Contract), slots.Select(x => x.Allowed));
        var registry = new ServiceRegistry(route.Scope, slots.Select(x => ServiceBinding.For<object>(x.Allowed.Binding, x.Contract)));
        using var services = new ServiceCollection().AddSingleton(registry).AddSingleton(new object()).BuildServiceProvider();
        var manifest = new BindingValidator(registry).Validate(services, bindings);
        string[] states = ["routing", "primary", "transferring", "deferred", "fallback"];
        var inbound = states.Select(x => new FactRule(x, "assignmentChanged", Pin("assignment"), FactKind.Reassignment))
            .Concat(states.Append("correction").Select(x => new FactRule(x, "ownerCancelled", Pin("owner"), FactKind.Cancellation)))
            .Append(new FactRule("correction", "ownerResubmitted", Pin("owner"), FactKind.External));
        var timer = new WorkflowTimer("deadline", "roundStartedAt", "escalate", "transferring",
            TimeSpan.FromHours(version == 3 ? 24 : 48));
        var policy = new TaskPolicy(manifest.Reference, [new("primaryAssigned", "User"), new("fallbackAssigned", "CandidatePool")],
            [new("approve", "ownerApproved"), new("reject", "ownerRejected"), new("return", "ownerReturned")],
            ["approve", "reject", "return"], inbound.ToImmutableArray(), pool)
        {
            Timing = new([timer], 300, true)
        };
        Assert.Empty(TaskSimulationPlan.Prepare(Fixture(Path.Combine("examples", $"review.{format}")), format, bindings, policy, registry, out var task));
        return VerifiedTimedPlan.Prepare(task!, registry, "editor", "source");
    }
}
