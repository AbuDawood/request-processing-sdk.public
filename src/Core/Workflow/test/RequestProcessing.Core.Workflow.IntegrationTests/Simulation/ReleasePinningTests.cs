using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Checks admission, retry and continuation across changes to a live route.</summary>
public sealed class ReleasePinningTests
{
    /// <summary>Keeps three real review visits open across cutover and rollback, then advances each original instance.</summary>
    /// <returns>Completes after all three pinned paths reach publication.</returns>
    [Fact]
    public async Task RollbackChangesNewAdmissionsWithoutMovingOpenReviews()
    {
        var (route, v1, v2) = PublishArticles();
        var initial = route.Current;
        var factory = new StartProbe(new WorkflowCoreSimulator().OpenAsync);
        await using var rehearsal = new ReleaseRehearsal(route, factory);
        var a = await rehearsal.StartAsync("A", "article-a");
        var first = await SubmitAsync(a.Session);

        var cutover = route.Activate(v2, initial, "editor", "Try editing");
        var retry = await rehearsal.StartAsync("A", "article-a");
        Assert.Equal(a.Admission, retry.Admission);
        Assert.Same(a.Session, retry.Session);
        Assert.Equal(first, CurrentWait(retry.Session));
        Assert.Equal(1, factory.Count);

        var b = await rehearsal.StartAsync("B", "article-b");
        var second = await SubmitAsync(b.Session);
        route.Activate(v1, cutover, "editor", "Restore draft");
        Assert.Throws<InvalidOperationException>(() => route.Activate(v2, initial, "editor", "Stale edit"));
        var c = await rehearsal.StartAsync("C", "article-c");
        var third = await SubmitAsync(c.Session);

        var runs = new[] { a, b, c };
        var waits = new[] { first, second, third };
        Assert.Equal(new[] { v1, v2, v1 }, runs.Select(run => run.Admission.Release));
        Assert.Equal(new long[] { 1, 2, 3 }, runs.Select(run => run.Admission.Generation));
        Assert.Distinct(runs.Select(run => run.Admission.RunId));
        Assert.Equal(waits, runs.Select(run => CurrentWait(run.Session)));
        Assert.Distinct(waits.Select(wait => wait.Instance));
        Assert.Distinct(waits.Select(wait => wait.Visit));

        var revisions = await Task.WhenAll(runs.Select((run, index) =>
            run.Session.SignalAsync(waits[index].Visit, "revise")));
        var destinations = new[] { "draft", "editing", "draft" };
        Assert.All(revisions, result => Assert.Equal(SimulationStatus.Waiting, result.Status));
        Assert.Equal(destinations, revisions.Select(result => result.Observations[^1].State));

        for (var i = 0; i < runs.Length; i++)
        {
            var (admission, session) = runs[i];
            var review = await SubmitAsync(session);
            var final = await session.SignalAsync(review.Visit, "accept");

            Assert.Equal(SimulationStatus.Completed, final.Status);
            Assert.Equal(waits[i].Instance, session.InstanceId);
            Assert.Equal(waits[i].Visit, final.Observations[1].VisitId);
            Assert.Equal(new[] { "draft", "review", destinations[i], "review", "published" },
                final.Observations.Select(item => item.State));
            Assert.Distinct(final.Observations.Select(item => item.VisitId));
            Assert.Equal(admission.Plan.Digest, final.Evidence.ReleaseDigest);
            Assert.Equal(admission.Release.Id, final.Evidence.ReleaseId);
            Assert.Equal(admission.Release.Version, final.Evidence.ReleaseVersion);
        }

        Assert.Equal(3, factory.Count);
    }

    /// <summary>Checks that a cancelled caller cannot abandon a shared native launch or cause a second start.</summary>
    /// <returns>Completes when the first release's session has been shared, then disposed by its owner.</returns>
    [Fact]
    public async Task ConcurrentRetriesJoinOnePendingStartAcrossCutover()
    {
        var (route, v1, v2) = PublishArticles();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new StartProbe(async (plan, token) =>
        {
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            return await new WorkflowCoreSimulator().OpenAsync(plan, token);
        });
        await using var rehearsal = new ReleaseRehearsal(route, factory);
        using var caller = new CancellationTokenSource();
        var first = rehearsal.StartAsync("A", "article-a", caller.Token);
        route.Activate(v2, route.Current, "editor", "Cut over while starting A");
        var retry = rehearsal.StartAsync("A", "article-a");
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var duplicate = rehearsal.StartAsync("A", "article-a");
        gate.SetResult();

        var runs = await Task.WhenAll(retry, duplicate);
        Assert.Equal(1, factory.Count);
        Assert.Equal(v1, runs[0].Admission.Release);
        Assert.Equal(runs[0].Admission, runs[1].Admission);
        Assert.Same(runs[0].Session, runs[1].Session);
        var session = runs[0].Session;
        Assert.Equal(v1.Version, session.Current.Evidence.ReleaseVersion);
        var draft = Assert.Single(session.Current.Observations);
        await rehearsal.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.SignalAsync(draft.VisitId, "submit"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => rehearsal.StartAsync("B", "article-b"));
    }

    /// <summary>Preserves a launch error for identical retries even when the route has moved.</summary>
    /// <returns>Completes after observing the same failure twice from one provider call.</returns>
    [Fact]
    public async Task AmbiguousStartFailureCannotRelaunchUnderAnotherRelease()
    {
        var (route, _, v2) = PublishArticles();
        var failure = new InvalidOperationException("No launch receipt");
        var factory = new StartProbe((_, _) => Task.FromException<IWorkflowSession>(failure));
        await using var rehearsal = new ReleaseRehearsal(route, factory);

        var first = await Assert.ThrowsAsync<InvalidOperationException>(() => rehearsal.StartAsync("A", "article-a"));
        route.Activate(v2, route.Current, "editor", "Try editing");
        var retry = await Assert.ThrowsAsync<InvalidOperationException>(() => rehearsal.StartAsync("A", "article-a"));

        Assert.Same(failure, first);
        Assert.Same(first, retry);
        Assert.Equal(1, factory.Count);
    }

    /// <summary>Confirms scope shutdown cancels an unfinished launch, including all waiting retries.</summary>
    /// <returns>Completes when both callers observe cancellation and repeated shutdown finishes.</returns>
    [Fact]
    public async Task DisposalCancelsOutstandingOpenOnce()
    {
        var (route, _, _) = PublishArticles();
        var pending = new TaskCompletionSource<IWorkflowSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new StartProbe((_, token) => pending.Task.WaitAsync(TimeSpan.FromSeconds(10), token));
        await using var rehearsal = new ReleaseRehearsal(route, factory);
        var start = rehearsal.StartAsync("A", "article-a");
        var retry = rehearsal.StartAsync("A", "article-a");

        await Task.WhenAll(rehearsal.DisposeAsync().AsTask(), rehearsal.DisposeAsync().AsTask());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry);
        Assert.Equal(1, factory.Count);
    }

    /// <summary>Closes a live session returned by a provider after rehearsal shutdown has begun.</summary>
    /// <returns>Completes once the pending start is cancelled and neither the session nor its key can be reused.</returns>
    [Fact]
    public async Task ShutdownDisposesLateSessionWithoutHandingItToTheCaller()
    {
        var (route, _, _) = PublishArticles();
        await using var session = await new WorkflowCoreSimulator().OpenAsync(ArticleFixture.Compile("yaml"));
        var draft = CurrentWait(session);
        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new StartProbe(async (_, token) =>
        {
            using var registration = token.Register(() => shutdown.TrySetResult());
            await shutdown.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return session;
        });
        await using var rehearsal = new ReleaseRehearsal(route, factory);
        var start = rehearsal.StartAsync("A", "article-a");

        await rehearsal.DisposeAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.SignalAsync(draft.Visit, "submit"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => rehearsal.StartAsync("A", "article-a"));
        Assert.Equal(1, factory.Count);
    }

    private static (ReleaseRoute Route, ReleaseKey V1, ReleaseKey V2) PublishArticles()
    {
        var catalog = new ReleaseCatalog(new WorkflowCompiler());
        var route = new ReleaseRoute(catalog);
        var v1 = catalog.Publish(ArticleFixture.Source("yaml"), "yaml").Release!.Key;
        var initial = route.Activate(v1, route.Current, "editor", "Select original");
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "publication-v2.json"));
        var v2 = catalog.Publish(source, "json").Release!.Key;
        Assert.Equal(new ReleaseKey("editorial.article", 1), v1);
        Assert.Equal(new ReleaseKey("editorial.article", 2), v2);
        Assert.Equal(initial, route.Current);
        return (route, v1, v2);
    }

    private static async Task<(string Instance, string Visit)> SubmitAsync(IWorkflowSession session)
    {
        var result = await session.SignalAsync(session.Current.Observations[^1].VisitId, "submit");
        Assert.Equal(SimulationStatus.Waiting, result.Status);
        Assert.Equal("review", result.Observations[^1].State);
        return CurrentWait(session);
    }

    private static (string Instance, string Visit) CurrentWait(IWorkflowSession session)
    {
        Assert.Equal(SimulationStatus.Waiting, session.Current.Status);
        Assert.NotEmpty(session.InstanceId);
        Assert.Equal("waiting", session.Current.Observations[^1].Checkpoint);
        return (session.InstanceId, session.Current.Observations[^1].VisitId);
    }

    private sealed class StartProbe(Func<WorkflowPlan, CancellationToken, Task<IWorkflowSession>> open)
        : IWorkflowSessionFactory
    {
        private int _count;

        /// <summary>Gets the number of provider launches observed across all callers.</summary>
        internal int Count => Volatile.Read(ref _count);

        /// <summary>Counts each attempt before invoking the provider, including failed launches.</summary>
        /// <param name="plan">Plan selected by the admission.</param>
        /// <param name="cancellationToken">Rehearsal shutdown token.</param>
        /// <returns>The provider's original launch task.</returns>
        public Task<IWorkflowSession> OpenAsync(WorkflowPlan plan, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return open(plan, cancellationToken);
        }
    }
}
