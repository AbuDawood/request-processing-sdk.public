using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Releases;

/// <summary>Checks publication parity with the existing rehearsal.</summary>
public sealed class DurableReleaseCatalogTests
{
    private static readonly ReleaseScope Scope = new("local", "articles");

    /// <summary>Preserves the first source across equivalent publications and verifies every persisted identity.</summary>
    /// <returns>Completion after verifying equivalence and damaged inputs.</returns>
    [Fact]
    public async Task ReadsVerifyOriginalContent()
    {
        var source = ArticleSources.Example("publication", "yaml");
        var store = new MemoryClaim();
        var catalog = new DurableReleaseCatalog(store, new(), TimeProvider.System);
        var first = await catalog.PublishAsync(Scope, source, "yaml", "editor", "first");
        var original = first.Artifact;
        var rehearsal = new ReleaseCatalog(new WorkflowCompiler()).Publish(source, "yaml").Release!;
        Assert.Equal(rehearsal.Plan.Digest, original.Digest);
        Assert.Equal(rehearsal.Plan.MachineDigest, original.MachineDigest);
        Assert.Equal("e61850e5d100a1001e137f3c96c0540d52dd134e08f5914eede43d21188c4f68", original.Digest);
        foreach (var json in new[] { ArticleSources.Example("publication", "json"), ArticleSources.Article(1, 1) })
        {
            Assert.Equal(original, (await catalog.PublishAsync(Scope, json, "json", "other", "retry")).Artifact);
        }
        Assert.Equal(source, original.Source);
        Assert.Equal("yaml", original.Format);
        Assert.Equal("editor", original.Publisher);
        Assert.Equal("first", original.Reason);
        Assert.Equal(TimeSpan.Zero, original.AtUtc.Offset);
        foreach (var damaged in new[]
        {
            original with { Source = source + "\n" }, original with { MachineDigest = "" },
            original with { Key = new("other", 1) }, original with { Scope = new("local", "Articles") },
            original with { Graph = original.Graph.Replace("dependencies", "ignored") },
            original with { Digest = "" }, original with { Format = "json" }, original with { MachineVersion = 2 },
            original with { Reader = 2 }
        })
        {
            store.Row = damaged;
            var error = await Assert.ThrowsAsync<ReleaseFailure>(() => catalog.ReadAsync(Scope, original.Key, original.Digest));
            Assert.Equal(damaged.Reader == 2 ? "unsupported-reader" : "corrupt-artifact", error.Code);
        }
    }

    /// <summary>Checks validation before storage and both conflict kinds against the existing catalog.</summary>
    /// <returns>Completion when both catalogs refuse the same sources.</returns>
    [Fact]
    public async Task RefusalsMatchRehearsal()
    {
        var rehearsal = new ReleaseCatalog(new WorkflowCompiler());
        var store = new MemoryClaim();
        var catalog = new DurableReleaseCatalog(store, new(), TimeProvider.System);
        foreach (var source in new[] { ArticleSources.Example("follow-up", "json"), ArticleSources.Article(1, 1, destination: "missing") })
        {
            var error = await Assert.ThrowsAsync<ReleaseFailure>(() => catalog.PublishAsync(Scope, source, "json", "actor", "retry"));
            Assert.Equal(Assert.Single(rehearsal.Publish(source, "json").Diagnostics).Code, error.Diagnostic!.Code);
            Assert.Null(store.Row);
        }
        ArticleSources.Publish(rehearsal, 1);
        await catalog.PublishAsync(Scope, ArticleSources.Article(1, 1), "json", "actor", "publish");
        foreach (var source in new[] { ArticleSources.Article(2, 1), ArticleSources.Article(1, 2, destination: "published") })
        {
            var error = await Assert.ThrowsAsync<ReleaseFailure>(() => catalog.PublishAsync(Scope, source, "json", "actor", "conflict"));
            Assert.Equal(Assert.Single(rehearsal.Publish(source, "json").Diagnostics).Code, error.Code);
        }
        Assert.Throws<ArgumentException>(() => new ReleaseScope("prod ", "catalog"));
        Assert.Throws<ArgumentException>(() => new ReleaseRouteKey(Scope, "type", "a/b", "default"));
    }

    private sealed class MemoryClaim : IReleaseStore
    {
        /// <summary>Holds the single winning row for controlled corruption checks.</summary>
        public ReleaseArtifact? Row
        {
            get; set;
        }

        /// <summary>Claims both keys or returns the existing release. Rejects a conflicting machine when the release is new.</summary>
        /// <param name="candidate">Validated publication.</param>
        /// <param name="cancellationToken">Cancels pending work.</param>
        /// <returns>The committed winner, including its original provenance.</returns>
        public Task<ReleaseArtifact> ClaimAsync(ReleaseArtifact candidate, CancellationToken cancellationToken)
        {
            if (Row != null && candidate.Key != Row.Key && candidate.MachineDigest != Row.MachineDigest)
            {
                throw new ReleaseFailure("machine-conflict");
            }
            return Task.FromResult(Row ??= candidate);
        }

        /// <summary>Reads the stored artifact together with its referenced machine digest.</summary>
        /// <param name="scope">Authorized catalog.</param>
        /// <param name="key">Exact revision.</param>
        /// <param name="cancellationToken">Cancels pending work.</param>
        /// <returns>The unverified record or null if the release is absent.</returns>
        public Task<ReleaseArtifact?> FindAsync(ReleaseScope scope, ReleaseKey key, CancellationToken cancellationToken) =>
            Task.FromResult(Row);
    }
}
