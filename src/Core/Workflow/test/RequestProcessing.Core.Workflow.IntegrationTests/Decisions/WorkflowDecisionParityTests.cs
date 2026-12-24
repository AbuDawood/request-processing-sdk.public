using RequestProcessing.Core.Workflow.Decisions;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.IntegrationTests.Simulation;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Decisions;

/// <summary>Compares standalone article decisions with checkpoints from independent native executions.</summary>
public sealed class WorkflowDecisionParityTests
{
    /// <summary>Keeps three reviews open across selection changes and checks each pinned release in both directions.</summary>
    /// <param name="format">Source format of the original article.</param>
    /// <param name="startWithV2">Selects the order of the two releases before rollback.</param>
    /// <returns>Completes after all original instances finish and refuse another signal.</returns>
    [Theory]
    [InlineData("json", false)]
    [InlineData("yaml", false)]
    [InlineData("json", true)]
    [InlineData("yaml", true)]
    public async Task RetainedPlansAgreeWithNativeReviewsAcrossCutoverAndRollback(string format, bool startWithV2)
    {
        var catalog = new ReleaseCatalog(new WorkflowCompiler());
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "publication-v2.json");
        var v1 = Assert.IsType<PublishedRelease>(catalog.Publish(ArticleFixture.Source(format), format).Release);
        var v2 = Assert.IsType<PublishedRelease>(catalog.Publish(File.ReadAllText(path), "json").Release);
        Assert.Equal(new ReleaseKey("editorial.article", 1), v1.Key);
        Assert.Equal(new ReleaseKey("editorial.article", 2), v2.Key);
        Assert.NotEqual(v1.Plan.Digest, v2.Plan.Digest);
        var (first, second) = startWithV2 ? (v2, v1) : (v1, v2);

        var route = new ReleaseRoute(catalog);
        await using var rehearsal = new ReleaseRehearsal(route, new WorkflowCoreSimulator());
        var initial = route.Activate(first.Key, route.Current, "editor", "Initial selection");
        var a = await OpenReviewAsync(rehearsal, "A");
        var cutover = route.Activate(second.Key, initial, "editor", "Cutover");
        var b = await OpenReviewAsync(rehearsal, "B");
        route.Activate(first.Key, cutover, "editor", "Rollback");
        var c = await OpenReviewAsync(rehearsal, "C");

        var runs = new[] { a, b, c };
        var pins = new[] { first, second, first };
        var destinations = startWithV2 ? new[] { "editing", "draft", "editing" } : new[] { "draft", "editing", "draft" };
        Assert.Equal(new long[] { 1, 2, 3 }, runs.Select(run => run.Admission.Generation));
        Assert.Distinct(runs.Select(run => run.Session.InstanceId));
        Assert.All(runs, run => Assert.Equal("review", run.Session.Current.Observations[^1].State));

        for (var i = 0; i < runs.Length; i++)
        {
            var (admission, session) = runs[i];
            Assert.Equal(pins[i].Key, admission.Release);
            Assert.Equal(pins[i].Plan.Digest, admission.ReleaseDigest);
            var instance = session.InstanceId;
            var review = session.Current.Observations[^1];
            Assert.NotEmpty(instance);
            Assert.Equal(SimulationStatus.Waiting, session.Current.Status);

            await SignalAsync(session, "revise", SimulationStatus.Waiting);
            await SignalAsync(session, "submit", SimulationStatus.Waiting);
            var completed = await SignalAsync(session, "accept", SimulationStatus.Completed);
            var refused = await SignalAsync(session, "revise", SimulationStatus.Failed);

            Assert.Equal(instance, session.InstanceId);
            Assert.Equal(review, completed.Observations[2]);
            Assert.Equal("A scripted input followed a completed workflow.", refused.Message);
            Assert.Equal(completed, session.Current);
            Assert.Equal(completed.Observations, refused.Observations);
            Assert.Equal(completed.Evidence, refused.Evidence);
            CompareTrace(pins[i].Plan, destinations[i], completed);
        }
    }

    private static async Task<RehearsalRun> OpenReviewAsync(ReleaseRehearsal rehearsal, string key)
    {
        var run = await rehearsal.StartAsync(key, $"article-{key}");
        Assert.Equal(SimulationStatus.Waiting, run.Session.Current.Status);
        await SignalAsync(run.Session, "accept", SimulationStatus.Waiting);
        await SignalAsync(run.Session, "submit", SimulationStatus.Waiting);
        return run;
    }

    private static async Task<SimulationResult> SignalAsync(IWorkflowSession session, string signal, SimulationStatus status)
    {
        var result = await session.SignalAsync(session.Current.Observations[^1].VisitId, signal);
        Assert.Equal(status, result.Status);
        return result;
    }

    private static void CompareTrace(WorkflowPlan plan, string revision, SimulationResult completed)
    {
        Assert.Equal(plan.ReleaseId, completed.Evidence.ReleaseId);
        Assert.Equal(plan.ReleaseVersion, completed.Evidence.ReleaseVersion);
        Assert.Equal(plan.Digest, completed.Evidence.ReleaseDigest);
        var trace = completed.Observations;
        Assert.Equal(6, trace.Count);
        Assert.Equal("draft", plan.Start);
        Assert.Equal(plan.Start, trace[0].State);
        Assert.Equal("waiting", trace[0].Checkpoint);
        Assert.Equal("applied", trace[0].Disposition);
        Assert.Equal(trace[0].VisitId, trace[1].VisitId);
        Assert.All(trace, step =>
        {
            Assert.NotEmpty(step.VisitId);
            Assert.Empty(step.Issued);
        });
        Assert.Distinct(trace.Skip(1).Select(step => step.VisitId));

        // These inputs are independent examples. No observer supplies a fact or a routing choice.
        CompareStep(trace[1], WorkflowMachine.Decide(plan, "draft", "accept"), "draft", unhandled: true);
        CompareStep(trace[2], WorkflowMachine.Decide(plan, "draft", "submit"), "review");
        CompareStep(trace[3], WorkflowMachine.Decide(plan, "review", "revise"), revision);
        CompareStep(trace[4], WorkflowMachine.Decide(plan, revision, "submit"), "review");
        CompareStep(trace[5], WorkflowMachine.Decide(plan, "review", "accept"), "published", terminal: true);

        var closed = WorkflowMachine.Decide(plan, "published", "revise");
        Assert.Equal(DecisionDisposition.Closed, closed.Disposition);
        Assert.Equal(trace[^1].State, closed.State);
        Assert.True(closed.IsTerminal);
        Assert.Empty(closed.Issued);
    }

    private static void CompareStep(SimulationObservation observed, WorkflowDecision decision, string expectedState,
        bool unhandled = false, bool terminal = false)
    {
        Assert.Equal(expectedState, observed.State);
        Assert.Equal(observed.State, decision.State);
        Assert.Equal(unhandled ? "unhandled" : "applied", observed.Disposition);
        Assert.Equal(unhandled ? DecisionDisposition.Unhandled : DecisionDisposition.Applied, decision.Disposition);
        Assert.Equal(terminal ? "completed" : "waiting", observed.Checkpoint);
        Assert.Equal(terminal, decision.IsTerminal);
        Assert.Empty(decision.Issued);
    }
}
