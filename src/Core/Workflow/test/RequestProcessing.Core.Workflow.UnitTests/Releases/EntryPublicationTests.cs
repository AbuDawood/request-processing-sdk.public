using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.UnitTests.Capabilities;
using RequestProcessing.Core.Workflow.UnitTests.Ingress;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Definitions.EntryExample;

namespace RequestProcessing.Core.Workflow.UnitTests.Releases;

/// <summary>Verifies portable, non-executable entry publications across detached catalog reads.</summary>
public sealed class EntryPublicationTests
{
    private const string Digest = "8a8d56f9025b55cbe47cb434de48bcf8036f2e954c939ec9659faf6a9488f193";
    private static readonly ReleaseKey Key = new("sample.route", 1);
    private static readonly ReleaseScope Scope = Route.Scope;

    private sealed class Store(ReleaseArtifact? initial = null) : IReleaseStore
    {
        /// <summary>Retains only the first claimed artifact.</summary>
        internal ReleaseArtifact? Row { get; private set; } = initial;

        /// <summary>Models a committed winner without retaining a compiler or host registry.</summary>
        /// <param name="candidate">Proposed stored artifact.</param>
        /// <param name="cancellationToken">Caller cancellation.</param>
        /// <returns>Previously claimed or original artifact.</returns>
        public Task<ReleaseArtifact> ClaimAsync(ReleaseArtifact candidate, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Row ??= candidate);
        }

        /// <summary>Returns the supplied row, including deliberately corrupt store responses.</summary>
        /// <param name="scope">Requested environment.</param>
        /// <param name="key">Requested revision.</param>
        /// <param name="cancellationToken">Caller cancellation.</param>
        /// <returns>Untrusted stored bytes or no result.</returns>
        public Task<ReleaseArtifact?> FindAsync(ReleaseScope scope, ReleaseKey key, CancellationToken cancellationToken) =>
            Task.FromResult(Row);
    }

    private sealed class Host
    {
        /// <summary>Retains the exact binding declaration selected for this test.</summary>
        internal BindingPlan Plan
        {
            get;
        }

        /// <summary>Supplies only the approved publication metadata.</summary>
        internal ServiceRegistry Registry
        {
            get;
        }

        /// <summary>Holds the independently approved host pin.</summary>
        internal HostManifestRef Expected
        {
            get;
        }

        /// <summary>Constructs fresh immutable host metadata.</summary>
        /// <param name="descriptor">Optional replacement binding for historical mismatch controls.</param>
        internal Host(EntryBindingDescriptor? descriptor = null)
        {
            var selected = descriptor ?? EntryFixture.Create();
            Plan = EntryFixture.Plan(selected);
            Registry = new ServiceRegistry(Scope, [ServiceBinding.ForEntry(selected)]);
            Expected = new BindingValidator(Registry).ValidateEntry(Plan).Reference;
        }

        /// <summary>Submits the same entry in either approved syntax.</summary>
        /// <param name="store">Destination catalog.</param>
        /// <param name="retry">Select YAML and alternate provenance for an equivalent retry.</param>
        /// <returns>First verified publication.</returns>
        internal Task<EntryPublication> Publish(Store store, bool retry = false) =>
            Catalog(store).PublishEntryAsync(Scope, retry ? YamlSource : JsonSource, retry ? "yaml" : "json",
                Registry, Plan, Expected, retry ? "other" : "first", retry ? "again" : "initial");

        /// <summary>Verifies untrusted store contents with the original independent digest.</summary>
        /// <param name="row">Detached artifact.</param>
        /// <returns>Verified historical publication.</returns>
        internal Task<EntryPublication> Read(ReleaseArtifact? row) =>
            Catalog(new Store(row)).ReadEntryAsync(Scope, Key, Digest, Registry, Plan, Expected);
    }

    private static DurableReleaseCatalog Catalog(Store store) => new(store, new WorkflowCompiler(), TimeProvider.System);

    private const string LocalSource = """
        language: workflow/1
        machine:
          id: routing
          version: 1
          start: ask
          slots: { route: review.route@1 }
          states:
            ask: { request: route, when: { reserved: ready } }
            ready: { end: true }
        releases:
          - id: sample.route
            version: 1
            use: routing@1
            bind: { route: example.assign@1 }
        """;

    /// <summary>Publishes one local entry using the unchanged reader-two publication path.</summary>
    /// <param name="outcome">The single outcome installed in both contract and graph.</param>
    /// <param name="policy">Optional explicit policy installed for this typed test handler.</param>
    /// <returns>Original catalog, detached row and independently reinstalled deployment.</returns>
    internal static async Task<(DurableReleaseCatalog Catalog, ReleaseArtifact Artifact, LocalEntryProfile Profile)> LocalAsync(
        string outcome = "reserved", EntryPolicy? policy = null)
    {
        EntryBindingDescriptor Descriptor()
        {
            var original = EntryFixture.Local(outcome: outcome);
            return policy == null ? original : EntryFixture.Create(original.Delivery, original.Evidence, policy,
                new(original.Evidence.Producer, null)
                {
                    Retry = policy.Retry
                }, original.Contract);
        }
        var host = new Host(Descriptor());
        var store = new Store();
        var catalog = Catalog(store);
        var source = LocalSource.Replace("reserved", outcome, StringComparison.Ordinal);
        var receipt = await catalog.PublishEntryAsync(Scope, source, "yaml", host.Registry, host.Plan, host.Expected,
            "editor", "entry");
        var pin = new DeploymentPin(Key, receipt.Digest, host.Expected, "workflow-core", 1,
            new ExecutableRef("graph", "1", new string('a', 64)));
        return (catalog, store.Row!, EntryFixture.Install(Descriptor()).WithDeployment(pin));
    }

    /// <summary>Publishes and independently restores a command with its historical reply sender.</summary>
    /// <param name="descriptor">Approved command descriptor.</param>
    /// <param name="replies">Original reply sender pin.</param>
    /// <returns>The stored command graph and verified installation.</returns>
    internal static async Task<(DurableReleaseCatalog Catalog, VerifiedEntryPlan Plan)> CommandAsync(EntryBindingDescriptor descriptor, CapabilityRef replies)
    {
        var host = new Host(descriptor);
        var catalog = Catalog(new Store());
        var source = LocalSource.Replace("reserved", descriptor.Contract.Outcomes.Keys.Single(), StringComparison.Ordinal)
            .Replace("ask", "dispatch", StringComparison.Ordinal).Replace("ready", "sent", StringComparison.Ordinal);
        var receipt = await catalog.PublishEntryAsync(Scope, source, "yaml", host.Registry, host.Plan, host.Expected,
            "editor", "command");
        var pin = new DeploymentPin(Key, receipt.Digest, host.Expected, "workflow-core", 1,
            new ExecutableRef("graph", "1", new string('c', 64)));
        var profile = EntryFixture.InstallCommand(descriptor, descriptor.Delivery.Transactions.Single().Unit!,
            replies, descriptor.Evidence.ResultEvent!).WithDeployment(pin);
        return (catalog, await catalog.ReadLocalEntryAsync(profile, receipt.Digest));
    }

    /// <summary>Checks that command-only sender evidence survives cold selection restoration.</summary>
    /// <returns>Completion after rejecting a changed sender under an otherwise unchanged manifest.</returns>
    [Fact]
    public async Task CommandActivationPinsIndependentReplyUnit()
    {
        var dispatch = EntryFixture.Pin("workflow.dispatch", 'a');
        var replies = EntryFixture.Pin("owner", 'b');
        var result = EntryFixture.Pin("result", 'c');
        var local = EntryFixture.Local(outcome: "delivered");
        var descriptor = EntryFixture.Create(local.Delivery with
        {
            Kind = "command",
            Transactions = [new("outbox", dispatch)]
        },
            local.Evidence with
            {
                ResultEvent = result
            }, installed: new(local.Evidence.Producer, dispatch), contract: local.Contract);
        var (catalog, plan) = await CommandAsync(descriptor, replies);
        var pin = plan.Profile.Deployment!;
        var route = new DurableReleaseRoute(Route, catalog, new IngressFixtures(), TimeProvider.System, plan.Profile);
        var selection = await route.ActivateLocalEntryAsync(Guid.NewGuid(), new(null, 0), pin, "operator", "initial");
        var bytes = selection.Metadata.Encode();
        var changed = EntryFixture.InstallCommand(descriptor, dispatch, EntryFixture.Pin(replies.Id, 'f'), result).WithDeployment(pin);
        Assert.Throws<ReleaseFailure>(() => ActivationMetadata.Restore(Route, selection.Receipt, selection.Metadata.Digest, bytes, changed));
        Assert.Equal(bytes, ActivationMetadata.Restore(Route, selection.Receipt, selection.Metadata.Digest, bytes, plan.Profile).Encode());
    }

    /// <summary>Verifies the durable digest and exact descriptor, and rules out the ordinary release reader.</summary>
    /// <returns>Completion after comparing stored and independently prepared graphs.</returns>
    [Fact]
    public async Task LocalExecutionKeepsThePublicationDigestAndChecksStoredBytes()
    {
        var (catalog, row, profile) = await LocalAsync();
        var prepared = profile.Prepare(LocalSource, "yaml");
        var restored = await catalog.ReadLocalEntryAsync(profile, row.Digest);
        Assert.Equal(row.Digest, prepared.Graph.Digest);
        Assert.Equal(row.Digest, restored.Graph.Digest);
        Assert.Equal(row.MachineDigest, restored.Graph.MachineDigest);
        Assert.Equal("ask", restored.RequestState);
        Assert.Equal("route", restored.Slot);
        Assert.True(restored.Graph.States[restored.Graph.States["ask"].Transitions["reserved"]].IsTerminal);
        Assert.Same(profile.Descriptor, restored.Descriptor);
        Assert.Same(profile.Manifest, restored.Manifest);
        await Refused("unsupported-reader", () => catalog.ReadAsync(Scope, Key, row.Digest));
        await Refused("unsupported-reader", () => catalog.ReadLocalEntryAsync(EntryFixture.Install(EntryFixture.Local()), row.Digest));
        await Refused("digest-mismatch", () => catalog.ReadLocalEntryAsync(profile, new string('0', 64)));
        foreach (var changed in new[] { row with { Graph = row.Graph + " " }, row with { Source = row.Source + " " },
            row with { Scope = new("test", "other") }, row with { MachineDigest = new string('1', 64) } })
        {
            Assert.Equal("corrupt-artifact", Assert.Throws<ReleaseFailure>(() => profile.Verify(changed)).Code);
        }
    }

    /// <summary>Refuses an initial ordinary state or a nonterminal result on an otherwise valid entry publication.</summary>
    [Fact]
    public void LocalExecutionRequiresOneInitialRequestAndTerminalResult()
    {
        var profile = EntryFixture.Install(EntryFixture.Local());
        var later = LocalSource.Replace("start: ask", "start: before", StringComparison.Ordinal)
            .Replace("states:", "states:\n    before: { when: { start: ask } }", StringComparison.Ordinal);
        var open = LocalSource.Replace("ready: { end: true }",
            "ready: { when: { finish: done } }\n    done: { end: true }", StringComparison.Ordinal);
        foreach (var source in new[] { later, open })
        {
            Assert.Equal("unsupported-entry", Assert.Throws<ReleaseFailure>(() => profile.Prepare(source, "yaml")).Code);
        }
    }

    /// <summary>Matches independent digests, preserves first provenance and verifies a serialized artifact.</summary>
    /// <returns>Completes after a fresh registry and catalog verify the original release.</returns>
    [Fact]
    public async Task EquivalentPublicationPreservesTheOriginalEvidence()
    {
        var host = new Host();
        var store = new Store();
        var first = await host.Publish(store);
        Assert.Equal(Key, first.Key);
        Assert.Equal(Digest, first.Digest);
        Assert.Equal("1fc0db165c92058c07b97578727ffe1badf12e4ba8e5fe1ebbdc44f3080c7217", first.MachineDigest);
        Assert.Equal(("first", "initial"), (first.Publisher, first.Reason));
        Assert.Equal(first, await host.Publish(store, retry: true));
        var row = Assert.IsType<ReleaseArtifact>(store.Row);
        Assert.Equal((2, JsonSource, "json"), (row.Reader, row.Source, row.Format));
        using var envelope = JsonDocument.Parse(row.Graph);
        Assert.Equal("workflow-entry/2", envelope.RootElement.GetProperty("format").GetString());
        Assert.Equal(EntryFixture.Create().Encode(),
            Encoding.UTF8.GetBytes(envelope.RootElement.GetProperty("descriptor").GetRawText()));
        Assert.Equal(first, await new Host().Read(JsonSerializer.Deserialize<ReleaseArtifact>(JsonSerializer.Serialize(row))));
        var changed = new Host(EntryFixture.Create(policy: EntryFixture.Policy with
        {
            Version = 2
        }));
        await Refused("release-conflict", () => changed.Publish(store));
        await Refused("corrupt-artifact", () => changed.Read(row));
        Assert.Equal(first, await host.Read(row));
    }

    /// <summary>Rebuilds each immutable field on read, including the original source checksum and syntax.</summary>
    /// <returns>Completes after each corrupt row is refused.</returns>
    [Fact]
    public async Task TamperingCannotSupplyAReplacementGraphOrReceipt()
    {
        var host = new Host();
        var store = new Store();
        await host.Publish(store);
        var row = store.Row!;
        var source = row.Source + " ";
        var checksum = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        foreach (var bad in new[]
        {
            row with { Scope = new("test", "other") },
            row with { Key = new(Key.Id, 2) },
            row with { Digest = new string('0', 64) },
            row with { Source = "{}" },
            row with { Source = source, SourceDigest = checksum },
            row with { Format = "yaml" },
            row with { MachineDigest = new string('0', 64) },
            row with { Graph = row.Graph.Replace("case.route", "other", StringComparison.Ordinal) },
            row with { Graph = row.Graph.Replace("binding/example.assign@1", "binding/other@1", StringComparison.Ordinal) }
        })
        {
            Assert.NotEqual(row, bad);
            await Refused("corrupt-artifact", () => host.Read(bad));
        }
        await Refused("unsupported-reader", () => host.Read(row with { Reader = 1 }));
        await Refused("unsupported-reader", () => Catalog(store).ReadAsync(Scope, Key, Digest));
        await Refused("missing-release", () => host.Read(null));
        await Refused("digest-mismatch", () => Catalog(store).ReadEntryAsync(Scope, Key, new string('b', 64),
            host.Registry, host.Plan, host.Expected));
    }

    /// <summary>Blocks a missing registration, copied hash, changed trust scope and invalid selection.</summary>
    /// <returns>Completes after the original metadata remains independently readable.</returns>
    [Fact]
    public async Task ADeclaredHashAloneCannotRecoverTheEntry()
    {
        var host = new Host();
        var store = new Store();
        var saved = await host.Publish(store);
        var catalog = Catalog(store);
        var copied = ServiceBinding.For<object>(saved.Binding, Contract());
        await Reject("missing-entry-binding", new(Scope, [copied]), host.Expected);
        await Reject("missing-binding", new(Scope, []), host.Expected);
        await Reject("manifest-mismatch", host.Registry, host.Expected with
        {
            Version = 2
        });
        await Reject("selection-mismatch", host.Registry, host.Expected, new("test", "another"));
        var wrongKey = await Assert.ThrowsAsync<BindingFailure>(() =>
            catalog.ReadEntryAsync(Scope, new(Key.Id, 2), Digest, host.Registry, host.Plan, host.Expected));
        Assert.Equal("selection-mismatch", wrongKey.Code);
        Assert.Equal(saved, await new Host().Read(store.Row));

        async Task Reject(string code, ServiceRegistry registry, HostManifestRef pin, ReleaseScope? scope = null)
        {
            var failure = await Assert.ThrowsAsync<BindingFailure>(() =>
                catalog.ReadEntryAsync(scope ?? Scope, Key, Digest, registry, host.Plan, pin));
            Assert.Equal(code, failure.Code);
        }
    }

    /// <summary>Denies invalid authoring before a write and prohibits DI from turning an artifact into a handler.</summary>
    /// <returns>Completes without a stored release or service lookup.</returns>
    [Fact]
    public async Task NoServiceOrRouteCanBeInferredFromTheDescriptor()
    {
        var host = new Host();
        var store = new Store();
        await Refused("missing-outcome", () => Catalog(store).PublishEntryAsync(Scope,
            JsonSource.Replace("chosen", "notDeclared", StringComparison.Ordinal), "json",
            host.Registry, host.Plan, host.Expected, "operator", "bad"));
        Assert.Null(store.Row);
        var services = new RegistryOnly(host.Registry);
        var error = Assert.Throws<BindingFailure>(() =>
            host.Registry.Resolve<object>(services, host.Plan, host.Expected, "route"));
        Assert.Equal("unsupported-execution", error.Code);
        Assert.Equal(0, services.Unexpected);
    }

    /// <summary>Prevents a callable alias from reusing a publication-only manifest to reach an adapter.</summary>
    [Fact]
    public void CopiedBindingIdentityCannotTransformPublicationIntoExecution()
    {
        var host = new Host();
        var callable = new ServiceRegistry(Scope,
            [ServiceBinding.For<object>(host.Plan.Links["route"].Binding, Contract())]);
        var services = new RegistryOnly(callable);
        var error = Assert.Throws<BindingFailure>(() => callable.Resolve<object>(services, host.Plan, host.Expected, "route"));
        Assert.Equal("manifest-mismatch", error.Code);
        Assert.Equal(0, services.Unexpected);
        var approved = new BindingValidator(callable).Validate(services, host.Plan);
        Assert.NotEqual(host.Expected, approved.Reference);
        Assert.NotNull(callable.Resolve<object>(services, host.Plan, approved.Reference, "route"));
    }

    private sealed class RegistryOnly(ServiceRegistry registry) : IServiceProvider
    {
        /// <summary>Counts unintended DI probes independently of exception wrapping.</summary>
        internal int Unexpected
        {
            get; private set;
        }

        /// <summary>Supplies only the explicit registry and detects unrelated access.</summary>
        /// <param name="serviceType">Requested collection type.</param>
        /// <returns>Registry collection or no registration.</returns>
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IEnumerable<ServiceRegistry>))
            {
                return new[] { registry };
            }
            Unexpected++;
            return serviceType == typeof(IEnumerable<object>) ? new object[] { new() } : null;
        }
    }

    private static async Task Refused(string code, Func<Task> operation) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<ReleaseFailure>(operation)).Code);
}
