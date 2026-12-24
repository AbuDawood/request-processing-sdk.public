using System.Collections;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Checks isolation and stopping conditions for private Workflow Core scenarios.</summary>
public sealed class IsolationTests
{
    /// <summary>Offers competing review signals to two simultaneous runs of the same release.</summary>
    /// <returns>Completes after verifying the separate waits, visits and terminal results.</returns>
    [Fact]
    public async Task ConcurrentReviewsReceiveOnlyTheirOwnSignals()
    {
        var plan = ArticleFixture.Compile("yaml");
        var simulator = new WorkflowCoreSimulator();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<SimulationResult> ReviewAsync(string outcome)
        {
            await start.Task;
            return await simulator.SimulateAsync(plan, ["submit", outcome]);
        }

        var revision = ReviewAsync("revise");
        var acceptance = ReviewAsync("accept");
        start.SetResult();
        var results = await Task.WhenAll(revision, acceptance);

        Assert.Equal(SimulationStatus.Waiting, results[0].Status);
        Assert.Equal(new[] { "draft", "review", "draft" }, results[0].Observations.Select(step => step.State));
        Assert.Equal(SimulationStatus.Completed, results[1].Status);
        Assert.Equal(new[] { "draft", "review", "published" }, results[1].Observations.Select(step => step.State));
        Assert.Distinct(results.SelectMany(result => result.Observations).Select(step => step.VisitId));
    }

    /// <summary>Checks that the lack of time to observe a checkpoint cannot count as a verified wait.</summary>
    /// <returns>Completes when the runner reports missing evidence without manufacturing a visit.</returns>
    [Fact]
    public async Task ExpiredObservationDeadlineIsInconclusive()
    {
        var simulator = new WorkflowCoreSimulator(TimeSpan.Zero);

        var result = await simulator.SimulateAsync(ArticleFixture.Compile("json"), ["submit"]);

        Assert.Equal(SimulationStatus.Inconclusive, result.Status);
        Assert.Empty(result.Observations);
    }

    /// <summary>Cancels a scenario at the first input and verifies the next run can use the same release.</summary>
    /// <returns>Completes after cancellation prevents the input from consuming the wait and a fresh run succeeds.</returns>
    [Fact]
    public async Task CancellingAWaitingScenarioDoesNotInterruptTheNextRun()
    {
        var simulator = new WorkflowCoreSimulator();
        var plan = ArticleFixture.Compile("json");
        using var cancellation = new CancellationTokenSource();

        var interrupted = await simulator.SimulateAsync(plan, new CancelOnRead(cancellation), cancellation.Token);
        var next = await simulator.SimulateAsync(plan, ["submit", "accept"]);

        Assert.Equal(SimulationStatus.Cancelled, interrupted.Status);
        var first = Assert.Single(interrupted.Observations);
        Assert.Equal("draft", first.State);
        Assert.Equal("waiting", first.Checkpoint);
        Assert.Equal(SimulationStatus.Completed, next.Status);
        Assert.Equal(new[] { "draft", "review", "published" }, next.Observations.Select(step => step.State));
    }

    // Trigger cancellation at input delivery without racing a short wall-clock delay.
    private sealed class CancelOnRead(CancellationTokenSource cancellation) : IReadOnlyList<string>
    {
        /// <summary>Number of scripted inputs in this scenario.</summary>
        public int Count => 1;

        /// <summary>Cancels the scenario when the runner requests its first signal.</summary>
        /// <param name="index">Zero-based index of the only scripted input.</param>
        /// <returns>The submit signal that should never consume the pending wait.</returns>
        public string this[int index]
        {
            get
            {
                if (index != 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                cancellation.Cancel();
                return "submit";
            }
        }

        /// <summary>Enumerates the signal at the point it would normally be delivered.</summary>
        /// <returns>An enumerator over the single cancellation-triggering input.</returns>
        public IEnumerator<string> GetEnumerator()
        {
            yield return this[0];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
