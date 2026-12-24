using System.Text.Json.Nodes;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Releases;

/// <summary>Verifies immutable machine and release keys within one rehearsal catalog.</summary>
public sealed class ReleaseCatalogTests
{
    private readonly ReleaseCatalog catalog = new(new WorkflowCompiler());

    /// <summary>Retains the exact accepted source across equivalent JSON, YAML and reordered submissions.</summary>
    /// <param name="format">The format that wins the first publication.</param>
    [Theory]
    [InlineData("yaml")]
    [InlineData("json")]
    public void EquivalentDocumentsReturnTheOriginalPublication(string format)
    {
        var source = ArticleSources.Example("publication", format);
        var first = catalog.Publish(source, format);
        var release = Assert.IsType<PublishedRelease>(first.Release);
        Assert.Empty(first.Diagnostics);
        Assert.Equal(new ReleaseKey("editorial.article", 1), release.Key);
        Assert.Equal("e61850e5d100a1001e137f3c96c0540d52dd134e08f5914eede43d21188c4f68", release.Plan.Digest);

        foreach (var syntax in new[] { "json", "yaml" })
        {
            var repeated = catalog.Publish(ArticleSources.Example("publication", syntax), syntax);
            Assert.Same(release, repeated.Release);
            Assert.Empty(repeated.Diagnostics);
        }

        var reordered = catalog.Publish(ArticleSources.Article(1, 1), "json");
        Assert.Same(release, reordered.Release);
        Assert.Equal(source, release.Source);
        Assert.Equal(format, release.Format);
    }

    /// <summary>Confirms rejected sources produce compiler diagnostics and cannot be selected.</summary>
    /// <param name="unsupported">Selects a valid out-of-profile definition instead of an invalid edge.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedSourceReservesNoRelease(bool unsupported)
    {
        var source = unsupported
            ? ArticleSources.Example("follow-up", "json")
            : ArticleSources.Article(1, 1, destination: "missing");
        var result = catalog.Publish(source, "json");

        Assert.Null(result.Release);
        Assert.Equal(unsupported ? "unsupported-feature" : "unknown-state", Assert.Single(result.Diagnostics).Code);
        var key = new ReleaseKey(unsupported ? "support.ticket" : "editorial.article", 1);
        var route = new ReleaseRoute(catalog);
        Assert.Throws<InvalidOperationException>(() => route.Activate(key, route.Current, "author", "Check absence"));
        Assert.NotNull(catalog.Publish(ArticleSources.Article(1, 1, key.Id), "json").Release);
    }

    /// <summary>Checks the same machine can serve another release revision or a different family.</summary>
    /// <param name="id">A release family sharing the machine.</param>
    /// <param name="version">The new release revision.</param>
    [Theory]
    [InlineData("editorial.article", 2)]
    [InlineData("other.article", 1)]
    public void IdenticalMachineMayBeSharedAcrossReleases(string id, int version)
    {
        var original = ArticleSources.Publish(catalog, 1);
        var next = catalog.Publish(ArticleSources.Article(1, version, id), "json");
        var shared = Assert.IsType<PublishedRelease>(next.Release);
        Assert.Equal(original.Plan.MachineDigest, shared.Plan.MachineDigest);
        Assert.NotEqual(original.Plan.Digest, shared.Plan.Digest);
        Assert.Equal(new ReleaseKey(id, version), shared.Key);
    }

    /// <summary>Checks a release collision leaves the proposed new machine revision available.</summary>
    [Fact]
    public void ReleaseConflictDoesNotReserveANewMachine()
    {
        var original = ArticleSources.Publish(catalog, 1);
        var conflict = catalog.Publish(ArticleSources.Article(2, 1, destination: "published"), "json");
        Assert.Null(conflict.Release);
        Assert.Equal("release-conflict", Assert.Single(conflict.Diagnostics).Code);
        Assert.Same(original, ArticleSources.Publish(catalog, 1));
        var accepted = ArticleSources.Publish(catalog, 2);
        Assert.Equal("draft", accepted.Plan.States["review"].Transitions["revise"]);
    }

    /// <summary>Checks that a graph edit requires a fresh machine key even under a different release.</summary>
    [Fact]
    public void MachineConflictDoesNotReserveANewRelease()
    {
        var original = ArticleSources.Publish(catalog, 1);
        var conflict = catalog.Publish(ArticleSources.Article(1, 2, destination: "published"), "json");
        Assert.Null(conflict.Release);
        Assert.Equal("machine-conflict", Assert.Single(conflict.Diagnostics).Code);
        var corrected = catalog.Publish(ArticleSources.Article(1, 2), "json");
        Assert.NotNull(corrected.Release);
        Assert.Equal(original.Plan.MachineDigest, corrected.Release.Plan.MachineDigest);
    }

    /// <summary>Checks concurrent publishers cannot install two different graphs under one machine.</summary>
    /// <returns>Completes after observing both publication decisions.</returns>
    [Fact]
    public async Task ConcurrentMachineClaimsHaveOneWinner()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<PublicationResult> Attempt(string source)
        {
            await start.Task;
            return catalog.Publish(source, "json");
        }

        var first = Attempt(ArticleSources.Article(1, 1));
        var second = Attempt(ArticleSources.Article(1, 2, destination: "published"));
        start.SetResult();
        var results = await Task.WhenAll(first, second);

        var accepted = Assert.Single(results, result => result.Release != null).Release!;
        var rejected = Assert.Single(results, result => result.Release == null);
        Assert.Equal("machine-conflict", Assert.Single(rejected.Diagnostics).Code);
        Assert.Same(accepted, catalog.Publish(accepted.Source, accepted.Format).Release);
    }
}

/// <summary>Prepares independent versions of the existing language fixture for publication and routing tests.</summary>
internal static class ArticleSources
{
    /// <summary>Reads an unchanged authored source from the shared workflow examples.</summary>
    /// <param name="name">Base name of the fixture.</param>
    /// <param name="format">File extension of the source.</param>
    /// <returns>Original text including whitespace.</returns>
    internal static string Example(string name, string format) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "examples", $"{name}.{format}"));

    /// <summary>Creates compact JSON with a reordered document and a selected release and graph.</summary>
    /// <param name="machine">The graph revision to declare and reference.</param>
    /// <param name="release">The release revision to publish.</param>
    /// <param name="id">Release family, defaulting to the original article.</param>
    /// <param name="destination">Destination for revise, defaulting to draft.</param>
    /// <returns>A new JSON document using the requested identities and transition.</returns>
    internal static string Article(int machine, int release, string id = "editorial.article", string destination = "draft")
    {
        var source = JsonNode.Parse(Example("publication", "json"))!.AsObject();
        var graph = source["machine"]!;
        graph["version"] = machine;
        graph["states"]!["review"]!["when"]!["revise"] = destination;
        var selected = source["releases"]![0]!;
        selected["id"] = id;
        selected["version"] = release;
        selected["use"] = FormattableString.Invariant($"publication@{machine}");
        source.Remove("language");
        source["language"] = "workflow/1";
        return source.ToJsonString();
    }

    /// <summary>Publishes an article with matching release and machine revisions.</summary>
    /// <param name="catalog">Scope in which to publish.</param>
    /// <param name="version">Revision number of both identities.</param>
    /// <returns>The accepted publication.</returns>
    internal static PublishedRelease Publish(ReleaseCatalog catalog, int version)
    {
        var result = catalog.Publish(Article(version, version), "json");
        Assert.Empty(result.Diagnostics);
        return Assert.IsType<PublishedRelease>(result.Release);
    }
}
