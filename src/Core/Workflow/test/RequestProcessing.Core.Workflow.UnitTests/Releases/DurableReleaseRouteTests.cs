using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.UnitTests.Capabilities;
using static RequestProcessing.Core.Workflow.UnitTests.Capabilities.BindingExamples;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Releases;

/// <summary>Compares route changes with the synchronous rehearsal under a controlled clock.</summary>
public sealed class DurableReleaseRouteTests
{
    /// <summary>Rollback advances the generation, preserves snapshots and refuses a stale expectation.</summary>
    /// <returns>Completion after comparing the full three-change history.</returns>
    [Fact]
    public async Task SameHistoryAndStaleRefusal()
    {
        var clock = new FixedClock();
        var catalog = new ReleaseCatalog(new WorkflowCompiler());
        var rehearsal = new ReleaseRoute(catalog, clock);
        var store = new TestStore();
        var route = new DurableReleaseRoute(new(new("test", "articles"), "article", "submit", "default"), store, store, clock);
        var initial = await route.InspectAsync();
        var first = ArticleSources.Publish(catalog, 1);
        var second = ArticleSources.Publish(catalog, 2);
        foreach (var publication in new[] { first, second, first })
        {
            var prior = rehearsal.Current;
            var current = rehearsal.Activate(publication.Key, prior, "operator", "select");
            var result = await route.ActivateAsync(Guid.NewGuid(), prior, publication.Key, publication.Plan.Digest, "operator", "select");
            Assert.Equal(current, result.Change.Current);
        }
        var stale = new RouteSelection(first.Key, 1);
        Assert.Throws<InvalidOperationException>(() => rehearsal.Activate(second.Key, stale, "op", "stale"));
        var error = await Assert.ThrowsAsync<ReleaseFailure>(() =>
            route.ActivateAsync(Guid.NewGuid(), stale, second.Key, second.Plan.Digest, "op", "stale"));
        Assert.Equal("stale-selection", error.Code);
        await Assert.ThrowsAsync<OverflowException>(() =>
            route.ActivateAsync(Guid.NewGuid(), new(first.Key, long.MaxValue), second.Key, second.Plan.Digest, "op", "overflow"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            route.ActivateAsync(Guid.NewGuid(), stale, second.Key, second.Plan.Digest, " ", "bad"));
        Assert.Empty(initial.History);
        Assert.Equal(rehearsal.History, (await route.InspectAsync()).History.Select(r => r.Change));
    }

    /// <summary>Requires the original installation for both activation and a fresh historical read.</summary>
    /// <returns>Completion after blocking unqualified, mismatched and tampered deployment evidence.</returns>
    [Fact]
    public async Task EntryActivationAndHistoryRequireExactIndependentInstallation()
    {
        var (catalog, _, profile) = await EntryPublicationTests.LocalAsync();
        var store = new ConfiguredStore();
        var key = profile.Manifest.Route;
        var pin = profile.Deployment!;
        var id = Guid.NewGuid();
        var empty = new RouteSelection(null, 0);
        var ordinary = new DurableReleaseRoute(key, catalog, store, new FixedClock());
        var route = new DurableReleaseRoute(key, catalog, store, new FixedClock(), profile);
        var changed = pin with
        {
            Executable = new ExecutableRef("different", "1", pin.Executable.Digest)
        };

        Task<ConfiguredSelection> Select(DurableReleaseRoute target, DeploymentPin deployment) =>
            target.ActivateLocalEntryAsync(id, empty, deployment, "operator", "enable");

        Assert.Equal("unsupported-reader", (await Assert.ThrowsAsync<ReleaseFailure>(() => Select(ordinary, pin))).Code);
        Assert.Equal("deployment-mismatch", (await Assert.ThrowsAsync<ReleaseFailure>(() => Select(route, changed))).Code);
        await Assert.ThrowsAsync<ReleaseFailure>(() =>
            route.ActivateConfiguredAsync(id, empty, pin, profile.Manifest, "operator", "enable"));
        Assert.Null(store.Saved);

        var active = await Select(route, pin);
        var restored = EntryFixture.Install(EntryFixture.Local()).WithDeployment(pin);
        var cold = new DurableReleaseRoute(key, catalog, store, new FixedClock(), restored);
        Assert.Equal(active.Guard, (await Select(cold, pin)).Guard);
        Assert.Equal(active.Guard, (await cold.CurrentAsync()).Guard);
        Assert.Equal(active.Metadata.Encode(), (await cold.AtAsync(1)).Metadata.Encode());
        Assert.Equal("unsupported-reader", (await Assert.ThrowsAsync<ReleaseFailure>(() => ordinary.AtAsync(1))).Code);
        var other = EntryFixture.Install(EntryFixture.Local()).WithDeployment(changed);
        var stale = new DurableReleaseRoute(key, catalog, store, new FixedClock(), other);
        Assert.Equal("deployment-mismatch", (await Assert.ThrowsAsync<ReleaseFailure>(() => stale.AtAsync(1))).Code);
        Assert.Throws<ReleaseFailure>(() => profile.WithDeployment(changed));
        Assert.Throws<ReleaseFailure>(() => ActivationMetadata.Restore(key, active.Receipt with
        {
            Id = Guid.NewGuid()
        },
            active.Metadata.Digest, active.Metadata.Encode(), restored));
    }

    /// <summary>Checks pre-write refusal, exact evidence reconstruction, tamper detection and old adapter behavior.</summary>
    /// <returns>Completion after all rejected commands and immutable data comparisons.</returns>
    [Fact]
    public async Task CheckedEvidenceIsScopedAndImmutable()
    {
        var store = new ConfiguredStore();
        var route = new DurableReleaseRoute(Route, store, store, new FixedClock());
        var release = ArticleSources.Publish(new ReleaseCatalog(new WorkflowCompiler()), 1);
        var profile = new BindingProfile("empty", 1, Route, []);
        var rule = new SelectionRule("rule", 1, Route, release.Key, profile.Reference);
        var manifest = Validate(Plan(profile, rule, [], []));
        var pin = new DeploymentPin(release.Key, release.Plan.Digest, manifest.Reference, "provider", 1,
            new ExecutableRef("graph", "rev-A7", Service.Digest));
        var id = Guid.NewGuid();
        var empty = new RouteSelection(null, 0);
        Task<ConfiguredSelection> Activate(DeploymentPin deployment) =>
            route.ActivateConfiguredAsync(id, empty, deployment, manifest, "editor", "deploy");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            route.ActivateConfiguredAsync(Guid.Empty, empty, pin, manifest, "editor", "bad"));
        await Assert.ThrowsAsync<OverflowException>(() =>
            route.ActivateConfiguredAsync(id, new(release.Key, long.MaxValue), pin, manifest, "editor", "bad"));
        await Assert.ThrowsAsync<BindingFailure>(() => Activate(pin with { Provider = "bad name" }));
        await Assert.ThrowsAsync<BindingFailure>(() => Activate(pin with { ProviderVersion = 0 }));
        await Assert.ThrowsAsync<BindingFailure>(() => Activate(pin with { ReleaseDigest = "wrong" }));
        await Assert.ThrowsAsync<BindingFailure>(() => Activate(pin with { Target = new("other", 1) }));
        await Assert.ThrowsAsync<BindingFailure>(() => Activate(pin with { Manifest = manifest.Reference with { Version = 2 } }));
        var another = new DurableReleaseRoute(new(Route.Scope, "other", "review", "standard"), store, store, new FixedClock());
        await Assert.ThrowsAsync<BindingFailure>(() => another.ActivateConfiguredAsync(id, empty, pin, manifest, "e", "bad"));
        var linked = new BindingProfile("policy", 1, Route, [new(Contract(), Link())]);
        var services = Validate(Plan(linked, new("rule", 1, Route, release.Key, linked.Reference)));
        var refusal = await Assert.ThrowsAsync<BindingFailure>(() =>
            route.ActivateConfiguredAsync(id, empty, pin with
            {
                Manifest = services.Reference
            }, services, "editor", "bad"));
        Assert.Equal("unsupported-bindings", refusal.Code);
        var large = new ExecutableRef("graph", new string('<', 3000), Service.Digest);
        Assert.Equal("configuration-too-large", (await Assert.ThrowsAsync<ReleaseFailure>(() =>
            Activate(pin with
            {
                Executable = large
            }))).Code);
        Assert.Null(store.Saved);
        var legacy = new DurableReleaseRoute(Route, store, new TestStore(), new FixedClock());
        Assert.Equal("configuration-unsupported", (await Assert.ThrowsAsync<ReleaseFailure>(() =>
            legacy.ActivateConfiguredAsync(id, empty, pin, manifest, "editor", "deploy"))).Code);

        var result = await Activate(pin);
        var bytes = result.Metadata.Encode();
        var digest = result.Metadata.Digest;
        var copy = ActivationMetadata.Restore(Route, result.Receipt, digest, bytes);
        Assert.Equal(pin, copy.Deployment);
        Assert.Equal(manifest.Encode(), copy.Manifest.Encode());
        Assert.Equal(manifest.Profile, copy.Manifest.Profile);
        Assert.Equal(manifest.Selection, copy.Manifest.Selection);
        Assert.Throws<ReleaseFailure>(() => ActivationMetadata.Restore(Route, result.Receipt with { Id = Guid.NewGuid() }, digest, bytes));
        Assert.Throws<ReleaseFailure>(() => ActivationMetadata.Restore(Route, result.Receipt, digest, []));
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        const string selector = "\"coordinate\":\"attendance.presence\"";
        Assert.Contains(selector, text);
        Assert.Contains("\"route\":", text);
        foreach (var damaged in new[]
        {
            text.Replace(selector, "\"RequestType\":\"attendance.presence\""),
            text.Replace(selector, "\"Coordinate\":\"attendance.presence\""),
            text.Replace(selector + ",", ""),
            text.Replace(selector, selector + "," + selector),
            text.Replace(selector, selector + ",\"requestType\":\"attendance.presence\""),
            text.Replace("\"rev-A7\"", "1"),
            text.Replace("\"rev-A7\"", "\"\""),
            text.Replace(manifest.Reference.Digest, "1b3b35c371e4c8653acef4a638c465bb2ddc18f57881a587de78267a6a2b918d")
        })
        {
            Assert.NotEqual(text, damaged);
            var attempted = System.Text.Encoding.UTF8.GetBytes(damaged);
            var checksum = Convert.ToHexStringLower(SHA256.HashData(attempted));
            Assert.Throws<ReleaseFailure>(() => ActivationMetadata.Restore(Route, result.Receipt, checksum, attempted));
        }
        foreach (var changed in new[]
        {
            new ExecutableRef("Graph", "rev-A7", Service.Digest),
            new ExecutableRef("graph", "rev-a7", Service.Digest),
            new ExecutableRef("graph", "rev-A7", new string('b', 64))
        })
        {
            Assert.Equal("change-conflict", (await Assert.ThrowsAsync<ReleaseFailure>(() =>
                Activate(pin with
                {
                    Executable = changed
                }))).Code);
        }
        var original = JsonNode.Parse(bytes)!;
        foreach (var key in new[] { "Reader", "Generation", "Manifest", "Rule", "Profile", "Deployment" })
        {
            var document = original.DeepClone();
            document[key] = key == "Reader" ? JsonValue.Create(2) : null;
            var altered = JsonSerializer.SerializeToUtf8Bytes(document);
            var code = Assert.Throws<ReleaseFailure>(() => ActivationMetadata.Restore(Route, result.Receipt,
                Convert.ToHexStringLower(SHA256.HashData(altered)), altered)).Code;
            Assert.Equal(key == "Reader" ? "unsupported-reader" : "corrupt-configuration", code);
        }
        bytes[0] ^= 1;
        Assert.Throws<ReleaseFailure>(() => ActivationMetadata.Restore(Route, result.Receipt, digest, bytes));
        Assert.Equal(copy.Encode(), (await route.CurrentAsync(result.Guard)).Metadata.Encode());
        Assert.Equal("change-conflict", (await Assert.ThrowsAsync<ReleaseFailure>(() => Activate(pin with { ProviderVersion = 2 }))).Code);
        Assert.Equal("stale-selection", (await Assert.ThrowsAsync<ReleaseFailure>(() =>
            route.CurrentAsync(result.Guard with
            {
                Digest = Service.Digest
            }))).Code);
    }

    private sealed class ConfiguredStore : TestStore, IConfiguredSelectionStore
    {
        /// <summary>Records only the first proposal to simulate replay after a lost response.</summary>
        internal ConfiguredSelection? Saved
        {
            get; private set;
        }

        /// <summary>Returns the first accepted proposal for comparison by the route.</summary>
        /// <param name="route">Fixture coordinates.</param>
        /// <param name="proposal">Candidate checked deployment.</param>
        /// <param name="cancellationToken">Unused for synchronous fixture work.</param>
        /// <returns>The retained proposal.</returns>
        public Task<ConfiguredSelection> CommitConfiguredAsync(ReleaseRouteKey route, ConfiguredSelection proposal,
            CancellationToken cancellationToken) => Task.FromResult(Saved ??= proposal);

        /// <summary>Exposes the recorded selection to the independent route validation.</summary>
        /// <param name="route">Fixture coordinates.</param>
        /// <param name="generation">Requested revision.</param>
        /// <param name="expected">Guard independently checked by the route.</param>
        /// <param name="cancellationToken">Unused for synchronous fixture work.</param>
        /// <returns>The retained proposal.</returns>
        public Task<ConfiguredSelection> ReadConfiguredAsync(ReleaseRouteKey route, long? generation,
            ConfigurationGuard? expected, CancellationToken cancellationToken) => Task.FromResult(Saved!);
    }

    private sealed class FixedClock : TimeProvider
    {
        /// <summary>Supplies a deterministic time for the history comparison.</summary>
        /// <returns>The Unix epoch in UTC.</returns>
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    private class TestStore : IReleaseReader, IRouteSelectionStore
    {
        private readonly List<SelectionReceipt> changes = [];
        private RouteSelection current = new(null, 0);

        /// <summary>Conditionally changes the head and appends one change or returns the original receipt on retry.</summary>
        /// <param name="route">Bound selection coordinates.</param>
        /// <param name="proposal">Verified target and exact expectation.</param>
        /// <param name="cancellationToken">Cancels pending work.</param>
        /// <returns>The committed change with this identifier or a stale-selection failure.</returns>
        public Task<SelectionReceipt> CommitAsync(ReleaseRouteKey route, SelectionReceipt proposal, CancellationToken cancellationToken)
        {
            if (current != proposal.Change.Previous)
            {
                throw new ReleaseFailure("stale-selection");
            }
            current = proposal.Change.Current;
            changes.Add(proposal);
            return Task.FromResult(proposal);
        }

        /// <summary>Reads committed history and head together.</summary>
        /// <param name="route">Bound selection coordinates.</param>
        /// <param name="cancellationToken">Cancels pending work.</param>
        /// <returns>An immutable snapshot, initially empty at generation zero.</returns>
        public Task<SelectionSnapshot> InspectAsync(ReleaseRouteKey route, CancellationToken cancellationToken) =>
            Task.FromResult(new SelectionSnapshot(current, changes.AsReadOnly().ToArray()));

        /// <summary>Loads and validates exactly one scoped publication.</summary>
        /// <param name="scope">Trusted catalog.</param>
        /// <param name="key">Exact release revision.</param>
        /// <param name="digest">Expected lowercase compiler digest.</param>
        /// <param name="cancellationToken">Cancels pending work.</param>
        /// <returns>The verified first publication or a release failure.</returns>
        public Task<VerifiedRelease> ReadAsync(ReleaseScope scope, ReleaseKey key, string digest, CancellationToken cancellationToken)
        {
            var source = ArticleSources.Article(key.Version, key.Version);
            var plan = new WorkflowCompiler().Compile(source, "json").Plan!;
            Assert.Equal(plan.Digest, digest);
            return Task.FromResult(new VerifiedRelease(new(scope, key, digest, plan.MachineId, plan.MachineVersion,
                plan.MachineDigest, 1, "", source, "json", "", "operator", "select", DateTimeOffset.UnixEpoch), plan));
        }
    }
}
