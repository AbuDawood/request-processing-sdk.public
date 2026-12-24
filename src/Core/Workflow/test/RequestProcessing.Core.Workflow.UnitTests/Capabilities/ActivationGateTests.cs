using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Capabilities.BindingExamples;

namespace RequestProcessing.Core.Workflow.UnitTests.Capabilities;

/// <summary>Proves the read-only preactivation boundary using the service-free publication reader.</summary>
public sealed class ActivationGateTests
{
    private static readonly ReleaseKey Article = new("editorial.article", 1);
    private static readonly ReleaseRouteKey ArticleRoute = new(Route.Scope, "article", "publish", "standard");
    private const string Digest = "e61850e5d100a1001e137f3c96c0540d52dd134e08f5914eede43d21188c4f68";

    /// <summary>Checks two host policies against one verified release with unchanged identity and history.</summary>
    /// <param name="format">Original service-free syntax.</param>
    /// <returns>Completion after checking both independent manifest references.</returns>
    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task ExactEmptyManifestPairsWithReaderOneOnly(string format)
    {
        var store = new TestStore();
        var catalog = new DurableReleaseCatalog(store, new(), TimeProvider.System);
        var release = await catalog.PublishAsync(Route.Scope, Example("publication", format), format, "test", "gate");
        var gate = new ActivationGate(catalog);
        var first = Empty(1);
        var next = Empty(2);
        Assert.NotEqual(first.Reference.Digest, next.Reference.Digest);
        foreach (var manifest in new[] { first, next })
        {
            var pair = await gate.CheckAsync(ArticleRoute, Article, Digest, manifest, manifest.Reference);
            Assert.Equal(release.Artifact, pair.Release.Artifact);
            Assert.Equal(Digest, pair.Release.Artifact.Digest);
            Assert.Equal(1, pair.Release.Artifact.Reader);
            Assert.Contains("\"dependencies\":{}", pair.Release.Artifact.Graph);
            Assert.Equal(manifest.Reference, pair.Manifest.Reference);
            Assert.Empty(pair.Manifest.Slots);
        }
        Assert.Equal(1, store.Claims);
        Assert.Empty((await store.InspectAsync(ArticleRoute, default)).History);
    }

    /// <summary>Refuses standalone service links, incomplete sets and corrupt pins without a route change.</summary>
    /// <returns>Completion after checking read failures and unchanged history.</returns>
    [Fact]
    public async Task SyntheticServicesCannotBeAttachedToAnOldRelease()
    {
        var store = new TestStore();
        var catalog = new DurableReleaseCatalog(store, new(), TimeProvider.System);
        var published = await catalog.PublishAsync(Route.Scope, Example("publication", "json"), "json", "test", "gate");
        var refused = await Assert.ThrowsAsync<ReleaseFailure>(() => catalog.PublishAsync(Route.Scope,
            Example("follow-up", "json"), "json", "test", "services"));
        Assert.Equal("unsupported-feature", refused.Code);
        var gate = new ActivationGate(catalog);
        var profile = new BindingProfile("article", 1, ArticleRoute, [new(Contract(), Link())]);
        var rule = new SelectionRule("rule", 1, ArticleRoute, Article, profile.Reference);
        var synthetic = Validate(Plan(profile, rule));
        Assert.Single(synthetic.Slots);
        Assert.Equal("unsupported-bindings", (await Assert.ThrowsAsync<BindingFailure>(() =>
            gate.CheckAsync(ArticleRoute, Article, Digest, synthetic, synthetic.Reference))).Code);
        Assert.Throws<BindingFailure>(() => Validate(Plan(profile, rule, [], [])));
        Assert.Throws<BindingFailure>(() => Validate(Plan(profile, rule, links: [])));
        var empty = Empty(1);
        Assert.Throws<BindingFailure>(() => Validate(Plan(new("empty", 1, ArticleRoute, []), required: [])));
        var wrongScope = new ReleaseScope("test", "another");
        foreach (var pin in new[]
        {
            empty.Reference with { Scope = wrongScope }, empty.Reference with { Version = 2 },
            empty.Reference with { Id = "other" }, empty.Reference with { Digest = Digest }
        })
        {
            Assert.Equal("manifest-mismatch", (await Assert.ThrowsAsync<BindingFailure>(() =>
                gate.CheckAsync(ArticleRoute, Article, Digest, empty, pin))).Code);
        }
        var wrongRoute = new ReleaseRouteKey(wrongScope, "article", "publish", "standard");
        await Assert.ThrowsAsync<BindingFailure>(() => gate.CheckAsync(wrongRoute, Article, Digest, empty, empty.Reference));
        await Assert.ThrowsAsync<BindingFailure>(() => gate.CheckAsync(ArticleRoute, new(Article.Id, 2), Digest, empty, empty.Reference));
        Assert.Equal("digest-mismatch", (await Assert.ThrowsAsync<ReleaseFailure>(() =>
            gate.CheckAsync(ArticleRoute, Article, Service.Digest, empty, empty.Reference))).Code);
        Assert.Equal(published.Artifact, store.Row);
        store.Row = published.Artifact with
        {
            Reader = 2
        };
        Assert.Equal("unsupported-reader", (await Assert.ThrowsAsync<ReleaseFailure>(() =>
            gate.CheckAsync(ArticleRoute, Article, Digest, empty, empty.Reference))).Code);
        Assert.Equal(1, store.Claims);
        Assert.Empty((await store.InspectAsync(ArticleRoute, default)).History);
    }

    private static string Example(string name, string format) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "examples", $"{name}.{format}"));

    private static HostManifest Empty(int version)
    {
        var profile = new BindingProfile("articles", version, ArticleRoute, []);
        return Validate(Plan(profile, new("rule", 1, ArticleRoute, Article, profile.Reference), [], []));
    }

    private sealed class TestStore : IReleaseStore, IRouteSelectionStore
    {
        /// <summary>Holds the publication between reads and permits deliberate damage.</summary>
        public ReleaseArtifact? Row
        {
            get; set;
        }

        /// <summary>Counts all publication writes in the test.</summary>
        public int Claims
        {
            get; private set;
        }

        private readonly List<SelectionReceipt> _history = [];

        /// <summary>Records the initial publication.</summary>
        /// <param name="candidate">Compiled article.</param>
        /// <param name="cancellationToken">Unused in-memory cancellation.</param>
        /// <returns>The retained article.</returns>
        public Task<ReleaseArtifact> ClaimAsync(ReleaseArtifact candidate, CancellationToken cancellationToken)
        {
            Claims++;
            Row = candidate;
            return Task.FromResult(candidate);
        }

        /// <summary>Returns the stored row for independent verification by the catalog.</summary>
        /// <param name="scope">Requested catalog.</param>
        /// <param name="key">Requested revision.</param>
        /// <param name="cancellationToken">Unused in-memory cancellation.</param>
        /// <returns>The test row, which may be absent or damaged.</returns>
        public Task<ReleaseArtifact?> FindAsync(ReleaseScope scope, ReleaseKey key, CancellationToken cancellationToken) =>
            Task.FromResult(Row);

        /// <summary>Detects any route write attempted against the controlled store.</summary>
        /// <param name="route">Route under observation.</param>
        /// <param name="proposal">Proposed change.</param>
        /// <param name="cancellationToken">Unused in-memory cancellation.</param>
        /// <returns>The recorded write.</returns>
        public Task<SelectionReceipt> CommitAsync(ReleaseRouteKey route, SelectionReceipt proposal,
            CancellationToken cancellationToken)
        {
            _history.Add(proposal);
            return Task.FromResult(proposal);
        }

        /// <summary>Reports whether the checks wrote route history.</summary>
        /// <param name="route">Observed route.</param>
        /// <param name="cancellationToken">Unused in-memory cancellation.</param>
        /// <returns>The history accumulated by the test store.</returns>
        public Task<SelectionSnapshot> InspectAsync(ReleaseRouteKey route, CancellationToken cancellationToken) =>
            Task.FromResult(new SelectionSnapshot(new(null, 0), _history.ToArray()));
    }
}
