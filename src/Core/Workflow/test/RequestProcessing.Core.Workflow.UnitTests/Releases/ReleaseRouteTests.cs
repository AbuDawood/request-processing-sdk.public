using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Releases;

/// <summary>Checks route selection and start identity independently of provider execution.</summary>
public sealed class ReleaseRouteTests
{
    private readonly ReleaseCatalog catalog = new(new WorkflowCompiler());

    /// <summary>Checks publishing alone cannot admit a start or change the currently selected release.</summary>
    [Fact]
    public void PublicationDoesNotSelectARelease()
    {
        var route = new ReleaseRoute(catalog);
        var first = ArticleSources.Publish(catalog, 1);
        Assert.Equal(new RouteSelection(null, 0), route.Current);
        Assert.Empty(route.History);
        Assert.Throws<InvalidOperationException>(() => route.Admit("A", "input"));

        var active = route.Activate(first.Key, route.Current, "author", "Initial route");
        ArticleSources.Publish(catalog, 2);
        Assert.Equal(active, route.Current);
        Assert.Same(first.Plan, route.Admit("A", "input").Plan);
        Assert.Single(route.History);
    }

    /// <summary>Rejects stale generations after rollback and mismatched release or missing target without changing history.</summary>
    [Fact]
    public void RollbackChecksTheEntirePriorSelection()
    {
        var clock = new FixedClock();
        var route = new ReleaseRoute(catalog, clock);
        var first = ArticleSources.Publish(catalog, 1);
        var second = ArticleSources.Publish(catalog, 2);
        var empty = route.Current;
        var initial = route.Activate(first.Key, empty, "author", "Initial route");
        var snapshot = route.History;
        var cutover = route.Activate(second.Key, initial, "reviewer", "Test revision");
        var rollback = route.Activate(first.Key, cutover, "operator", "Restore revision");

        Assert.Equal(new RouteSelection(first.Key, 3), rollback);
        Assert.Throws<InvalidOperationException>(() => route.Activate(second.Key, initial, "author", "Stale"));
        var wrongRelease = new RouteSelection(second.Key, 3);
        Assert.Throws<InvalidOperationException>(() => route.Activate(second.Key, wrongRelease, "author", "Mismatched"));
        var missing = new ReleaseKey(first.Key.Id, 3);
        Assert.Throws<InvalidOperationException>(() => route.Activate(missing, rollback, "author", "Unpublished"));
        Assert.Equal(rollback, route.Current);

        Assert.Single(snapshot);
        var history = route.History;
        Assert.Equal(3, history.Count);
        Assert.Equal(empty, history[0].Previous);
        Assert.Equal(initial, history[0].Current);
        Assert.Equal(cutover, history[2].Previous);
        Assert.Equal(rollback, history[2].Current);
        Assert.Equal("operator", history[2].Actor);
        Assert.Equal("Restore revision", history[2].Reason);
        Assert.Equal(clock.GetUtcNow(), history[2].AtUtc);
    }

    /// <summary>Checks only one competing change based on the same selection can commit.</summary>
    /// <returns>Completes after both activations finish and the surviving history entry is checked.</returns>
    [Fact]
    public async Task ConcurrentActivationsProduceOneSelectionAndHistoryEntry()
    {
        var route = new ReleaseRoute(catalog);
        var initial = route.Current;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ReleaseKey?> TryActivate(ReleaseKey key)
        {
            await start.Task;
            try
            {
                return route.Activate(key, initial, key.Id, $"Choose {key.Version}").Release;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        var first = TryActivate(ArticleSources.Publish(catalog, 1).Key);
        var second = TryActivate(ArticleSources.Publish(catalog, 2).Key);
        start.SetResult();
        var outcomes = await Task.WhenAll(first, second);
        var winner = Assert.Single(outcomes, key => key != null)!;
        Assert.Equal(new RouteSelection(winner, 1), route.Current);
        var change = Assert.Single(route.History);
        Assert.Equal(route.Current, change.Current);
        Assert.Equal($"Choose {winner.Version}", change.Reason);
    }

    /// <summary>Preserves both the original receipt and plan across concurrent retries, activation and conflicting input.</summary>
    /// <returns>Completes once all racing callers have received their receipts.</returns>
    [Fact]
    public async Task ConcurrentRetriesShareOneImmutableAdmission()
    {
        var route = new ReleaseRoute(catalog);
        var first = ArticleSources.Publish(catalog, 1);
        var second = ArticleSources.Publish(catalog, 2);
        var active = route.Activate(first.Key, route.Current, "author", "Initial route");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 8).Select(async _ =>
        {
            await start.Task;
            return route.Admit("A", "input");
        }).ToArray();
        start.SetResult();
        var receipts = await Task.WhenAll(attempts);
        var original = receipts[0];
        Assert.All(receipts, receipt => Assert.Same(original, receipt));

        route.Activate(second.Key, active, "author", "Cutover");
        Assert.Throws<InvalidOperationException>(() => route.Admit("A", "INPUT"));
        Assert.Same(original, route.Admit("A", "input"));
        Assert.NotEqual(Guid.Empty, original.RunId);
        Assert.Equal(("A", "input", 1L), (original.StartKey, original.InputIdentity, original.Generation));
        Assert.Equal(first.Key, original.Release);
        Assert.Same(first.Plan, original.Plan);
        Assert.Equal(first.Plan.Digest, original.ReleaseDigest);
        var another = route.Admit("B", "input");
        Assert.NotEqual(original.RunId, another.RunId);
        Assert.Same(second.Plan, another.Plan);
        Assert.Equal(2, another.Generation);
    }

    /// <summary>Verifies a start racing cutover observes a whole selection at one generation.</summary>
    /// <returns>Completes after concurrent admission and activation have both returned.</returns>
    [Fact]
    public async Task RacingStartCannotMixTheGenerationAndPlan()
    {
        var first = ArticleSources.Publish(catalog, 1);
        var second = ArticleSources.Publish(catalog, 2);
        var route = new ReleaseRoute(catalog);
        var initial = route.Activate(first.Key, route.Current, "author", "Initial route");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admit = Task.Run(async () =>
        {
            await start.Task;
            return route.Admit("A", "input");
        });
        var activate = Task.Run(async () =>
        {
            await start.Task;
            return route.Activate(second.Key, initial, "author", "Cutover");
        });
        start.SetResult();
        await Task.WhenAll(admit, activate);
        var receipt = await admit;
        var expected = receipt.Generation switch
        {
            1 => first,
            2 => second,
            _ => throw new InvalidOperationException("Unexpected admission generation.")
        };
        Assert.Equal(expected.Key, receipt.Release);
        Assert.Same(expected.Plan, receipt.Plan);
        Assert.Same(receipt, route.Admit("A", "input"));
    }

    /// <summary>Checks that both route and catalog boundaries isolate identical start keys.</summary>
    [Fact]
    public void IndependentScopesCannotShareAdmissions()
    {
        var first = new ReleaseRoute(catalog);
        var sibling = new ReleaseRoute(catalog);
        var secondCatalog = new ReleaseCatalog(new WorkflowCompiler());
        var other = new ReleaseRoute(secondCatalog);
        var release = ArticleSources.Publish(catalog, 1);
        Assert.Throws<InvalidOperationException>(() => other.Activate(release.Key, other.Current, "author", "Unknown here"));
        ArticleSources.Publish(secondCatalog, 1);

        var runIds = new List<Guid>();
        foreach (var route in new[] { first, sibling, other })
        {
            route.Activate(release.Key, route.Current, "author", "Initial route");
            runIds.Add(route.Admit("A", "input").RunId);
        }

        Assert.Distinct(runIds);
    }

    private sealed class FixedClock : TimeProvider
    {
        /// <summary>Provides one deterministic rehearsal instant for the history assertion.</summary>
        /// <returns>The stable UTC instant independent of the host clock.</returns>
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 15, 8, 30, 0, TimeSpan.Zero);
    }
}
