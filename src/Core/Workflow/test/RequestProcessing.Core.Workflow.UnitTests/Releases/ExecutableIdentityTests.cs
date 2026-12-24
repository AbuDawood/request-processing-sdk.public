using System.Globalization;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Releases;

/// <summary>Exercises a nonnumeric provider independently of the native adapter and SQL.</summary>
public sealed class ExecutableIdentityTests
{
    private static readonly ReleaseScope Scope = new("test", "editorial");
    private static readonly string Digest = new('a', 64);
    private static readonly HostManifestRef Manifest = new(Scope, "host", 3, Digest);

    /// <summary>Uses a trusted selector without any classification or provider vocabulary.</summary>
    [Fact]
    public void CoordinatesAreScopedOrdinalSegments()
    {
        var key = new ReleaseRouteKey(Scope, coordinate: "editorial.intake", purpose: "review", variant: "standard");
        Assert.Equal(key, new ReleaseRouteKey(Scope, key.Coordinate, "review", "standard"));
        Assert.NotEqual(key, new ReleaseRouteKey(Scope, "Editorial.intake", "review", "standard"));
        Assert.Equal(key, JsonSerializer.Deserialize<ReleaseRouteKey>(JsonSerializer.Serialize(key)));
        Assert.Equal(80, new ReleaseRouteKey(Scope, new string('x', 80), "review", "standard").Coordinate.Length);
        foreach (var invalid in new[] { "", " ", "1start", "a/b", "a\n", new string('x', 81) })
        {
            Assert.Throws<ArgumentException>(() => new ReleaseRouteKey(Scope, invalid, "review", "standard"));
        }
    }

    /// <summary>Checks an exact ordinal provider registry and diagnostic JSON under different cultures.</summary>
    /// <param name="culture">Culture in which the opaque pins are serialized and resolved.</param>
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("ar-EG")]
    public void ProviderRevisionsAreIndependentOfGraphTokens(string culture)
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var registry = new Dictionary<(string, int, string, string), string>();
            var entries = new HashSet<EntryPins>();
            string[] tokens = ["rev-A7", "rev-a7", "1", "01", "é", "e\u0301", " 1 "];
            foreach (var token in tokens)
            {
                var graph = new ExecutableRef("graph-x", token, Digest);
                var pin = new DeploymentPin(new("article", 2), Digest, Manifest, "engine-a", 7, graph);
                var restored = JsonSerializer.Deserialize<DeploymentPin>(JsonSerializer.Serialize(pin))!;
                Assert.Equal(pin, restored);
                Assert.Equal(7, restored.ProviderVersion);
                Assert.Equal(2, restored.Target.Version);
                registry.Add((restored.Provider, restored.ProviderVersion, graph.Id, restored.Executable.Version), graph.Digest);
                var entry = new EntryPins(Digest, Manifest, graph.Id, token);
                Assert.True(entries.Add(JsonSerializer.Deserialize<EntryPins>(JsonSerializer.Serialize(entry))!));
                var report = new SimulationEvidence(Digest, graph.Id, token, "compiler", "adapter", "engine",
                    new Dictionary<string, string>(), "article", 2);
                Assert.Equal(token, JsonSerializer.Deserialize<SimulationEvidence>(JsonSerializer.Serialize(report))!.DefinitionVersion);
                Assert.Throws<BindingFailure>(() => entry with { DefinitionVersion = "" });
                Assert.Throws<BindingFailure>(() => report with { DefinitionVersion = null! });
            }
            foreach (var token in tokens)
            {
                Assert.Equal(Digest, registry[("engine-a", 7, "graph-x", token)]);
                Assert.Contains(new EntryPins(Digest, Manifest, "graph-x", token), entries);
            }
            Assert.False(registry.ContainsKey(("engine-a", 8, "graph-x", "1")));
            Assert.False(registry.ContainsKey(("engine-a", 7, "graph-X", "1")));
            Assert.False(registry.ContainsKey(("engine-b", 7, "graph-x", "1")));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    /// <summary>Prevents invalid Unicode, absent tokens and malformed artifact digests entering a pin.</summary>
    [Fact]
    public void InvalidPinsAreRejectedWithoutNormalization()
    {
        foreach (var bad in new[] { null!, "", "\uD800" })
        {
            Assert.Throws<BindingFailure>(() => new ExecutableRef("graph", bad, Digest));
            Assert.Throws<BindingFailure>(() => new EntryPins(Digest, Manifest, "graph", bad));
        }
        Assert.Throws<BindingFailure>(() => new ExecutableRef("graph", "1", Digest.ToUpperInvariant()));
    }
}
