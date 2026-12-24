using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Exercises native waits and terminal checkpoints while the same session remains open.</summary>
public sealed class WorkflowSessionTests
{
    /// <summary>Confirms an early acceptance stays unhandled and old snapshots keep their original evidence.</summary>
    /// <returns>Completes after comparing the live trace to the equivalent one-shot simulation.</returns>
    [Fact]
    public async Task UnhandledInputDoesNotConsumeTheCurrentOrNextWait()
    {
        var simulator = new WorkflowCoreSimulator();
        var plan = ArticleFixture.Compile("yaml");
        await using var session = await simulator.OpenAsync(plan);
        var initial = session.Current;
        var draft = Assert.Single(initial.Observations);

        var early = await session.SignalAsync(draft.VisitId, "accept");
        Assert.Equal(SimulationStatus.Waiting, early.Status);
        Assert.Equal(draft.VisitId, early.Observations[^1].VisitId);
        Assert.Equal("unhandled", early.Observations[^1].Disposition);

        var submitted = await session.SignalAsync(draft.VisitId, "submit");
        var review = submitted.Observations[^1];
        Assert.Equal(SimulationStatus.Waiting, submitted.Status);
        Assert.Equal("review", review.State);
        Assert.NotEqual(draft.VisitId, review.VisitId);

        var completed = await session.SignalAsync(review.VisitId, "accept");
        Assert.Equal(SimulationStatus.Completed, completed.Status);
        Assert.Equal("published", completed.Observations[^1].State);
        Assert.Single(initial.Observations);
        Assert.Equal(new[] { "applied", "unhandled" }, early.Observations.Select(item => item.Disposition));
        Assert.Equal(review, submitted.Observations[^1]);

        var scripted = await simulator.SimulateAsync(plan, ["accept", "submit", "accept"]);
        Assert.Equal(completed.Status, scripted.Status);
        Assert.Equal(completed.Observations.Select(item => (item.State, item.Disposition, item.Checkpoint)),
            scripted.Observations.Select(item => (item.State, item.Disposition, item.Checkpoint)));
    }

    /// <summary>Ensures a signal for an earlier review cannot approve a later visit to that same state.</summary>
    /// <returns>Completes when the replacement review remains open after the stale submission.</returns>
    [Fact]
    public async Task ReenteringReviewDoesNotRestoreAuthorityToTheOldVisit()
    {
        await using var session = await new WorkflowCoreSimulator().OpenAsync(ArticleFixture.Compile("json"));
        var first = await session.SignalAsync(session.Current.Observations[^1].VisitId, "submit");
        var firstReview = first.Observations[^1].VisitId;
        var revision = await session.SignalAsync(firstReview, "revise");
        var second = await session.SignalAsync(revision.Observations[^1].VisitId, "submit");
        Assert.Equal("review", second.Observations[^1].State);
        Assert.NotEqual(firstReview, second.Observations[^1].VisitId);

        var stale = await session.SignalAsync(firstReview, "accept");

        Assert.Equal(SimulationStatus.StaleVisit, stale.Status);
        Assert.Equal(SimulationStatus.Waiting, session.Current.Status);
        Assert.Equal(second.Observations, session.Current.Observations);
    }

    /// <summary>Races two callers using the same observed review and checks that only one advances it.</summary>
    /// <returns>Completes after one acceptance and one stale reply on the original instance.</returns>
    [Fact]
    public async Task CompetingAcceptancesConsumeOneReviewOnce()
    {
        await using var session = await new WorkflowCoreSimulator().OpenAsync(ArticleFixture.Compile("json"));
        var review = await session.SignalAsync(session.Current.Observations[^1].VisitId, "submit");
        var visit = review.Observations[^1].VisitId;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<SimulationResult> AcceptAsync()
        {
            await gate.Task;
            return await session.SignalAsync(visit, "accept");
        }

        var first = AcceptAsync();
        var second = AcceptAsync();
        gate.SetResult();
        var replies = await Task.WhenAll(first, second);

        Assert.Single(replies, reply => reply.Status == SimulationStatus.Completed);
        Assert.Single(replies, reply => reply.Status == SimulationStatus.StaleVisit);
        Assert.Equal(SimulationStatus.Completed, session.Current.Status);
        Assert.Equal(new[] { "draft", "review", "published" }, session.Current.Observations.Select(item => item.State));
    }

    /// <summary>Checks cancellation before delivery without confusing cancellation with a consumed wait.</summary>
    /// <returns>Completes after a fresh offer advances the original draft exactly once.</returns>
    [Fact]
    public async Task CancelledSignalLeavesTheWaitAvailable()
    {
        await using var session = await new WorkflowCoreSimulator().OpenAsync(ArticleFixture.Compile("json"));
        var draft = Assert.Single(session.Current.Observations);
        var cancelled = await session.SignalAsync(draft.VisitId, "submit", new CancellationToken(canceled: true));

        Assert.Equal(SimulationStatus.Cancelled, cancelled.Status);
        Assert.Equal(SimulationStatus.Waiting, session.Current.Status);
        Assert.Equal(draft, Assert.Single(session.Current.Observations));
        var result = await session.SignalAsync(draft.VisitId, "submit");
        Assert.Equal(new[] { "draft", "review" }, result.Observations.Select(item => item.State));
    }

    /// <summary>Verifies missing checkpoint evidence and repeated disposal on an incomplete session.</summary>
    /// <returns>Completes when the abandoned session refuses further signals.</returns>
    [Fact]
    public async Task MissingCheckpointCannotProduceAWaitOrLeaveAnOpenSessionAfterDisposal()
    {
        var simulator = new WorkflowCoreSimulator(TimeSpan.Zero);
        await using var session = await simulator.OpenAsync(ArticleFixture.Compile("json"));

        Assert.Equal(SimulationStatus.Inconclusive, session.Current.Status);
        Assert.Empty(session.Current.Observations);
        await session.DisposeAsync();
        await session.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.SignalAsync("missing", "submit"));
    }

    /// <summary>Confirms disposing a live wait prevents further signals while retaining its last observation.</summary>
    /// <returns>Completes after both cleanup requests finish and the old visit refuses an input.</returns>
    [Fact]
    public async Task ConcurrentDisposalCannotAdvanceAnOpenDraft()
    {
        var session = await new WorkflowCoreSimulator().OpenAsync(ArticleFixture.Compile("yaml"));
        var wait = session.Current;

        await Task.WhenAll(session.DisposeAsync().AsTask(), session.DisposeAsync().AsTask());

        var draft = Assert.Single(wait.Observations);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.SignalAsync(draft.VisitId, "submit"));
        Assert.Equal(draft, Assert.Single(session.Current.Observations));
    }
}
