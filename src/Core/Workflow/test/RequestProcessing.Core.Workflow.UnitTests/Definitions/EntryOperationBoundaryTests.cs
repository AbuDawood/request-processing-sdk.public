using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Definitions.EntryExample;

namespace RequestProcessing.Core.Workflow.UnitTests.Definitions;

/// <summary>Provides independently replaceable source, deployment and host policy for the routing example.</summary>
internal static class EntryExample
{
    /// <summary>Declares one parameterless service and two explicit result destinations.</summary>
    internal const string JsonSource = """
        {
          "language": "workflow/1",
          "machine": {
            "id": "routing", "version": 1, "start": "ask",
            "slots": { "route": "review.route@1" },
            "states": {
              "ask": { "request": "route", "when": { "chosen": "ready", "missing": "hold" } },
              "ready": { "end": true },
              "hold": { "end": true }
            }
          },
          "releases": [
            { "id": "sample.route", "version": 1, "use": "routing@1",
              "bind": { "route": "example.assign@1" } }
          ]
        }
        """;

    /// <summary>Expresses the routing example in the alternative syntax.</summary>
    internal const string YamlSource = """
        language: workflow/1
        machine:
          id: routing
          version: 1
          start: ask
          slots: { route: review.route@1 }
          states:
            ask: { request: route, when: { chosen: ready, missing: hold } }
            ready: { end: true }
            hold: { end: true }
        releases:
          - id: sample.route
            version: 1
            use: routing@1
            bind: { route: example.assign@1 }
        """;

    /// <summary>Names the authorized environment and routing purpose.</summary>
    internal static ReleaseRouteKey Route { get; } = new(new("test", "authoring"), "article", "review", "main");

    /// <summary>Identifies the host's independently pinned service version.</summary>
    internal static CapabilityRef Service { get; } = new("example.assign", 1, new string('a', 64));

    /// <summary>Defines the contract independently from the source's declared outcome routes.</summary>
    /// <param name="mode">Permitted service use.</param>
    /// <param name="input">Replacement argument schema.</param>
    /// <param name="outcomes">Replacement outcome schemas.</param>
    /// <returns>Typed metadata with no live service.</returns>
    internal static ServiceContract Contract(string mode = "entry", WorkflowDataContract? input = null,
        IEnumerable<KeyValuePair<string, WorkflowDataContract>>? outcomes = null)
    {
        var result = new WorkflowDataContract<string>("answer", 1, WorkflowDataRole.OperationResult,
            [], _ => new Dictionary<string, object?>(), _ => "");
        return new ServiceContract("review.route", 1, mode, input ?? new WorkflowDataContract<string>(
            "args", 1, WorkflowDataRole.OperationInput, [], _ => new Dictionary<string, object?>(), _ => ""),
            outcomes ?? [new("chosen", result), new("missing", result)]);
    }

    /// <summary>Creates exact service metadata without registering or constructing any service.</summary>
    /// <param name="contract">Optional alternate registered contract.</param>
    /// <param name="service">Optional alternate implementation.</param>
    /// <returns>A descriptor for the test registry.</returns>
    internal static ServiceBinding Binding(ServiceContract? contract = null, CapabilityRef? service = null) =>
        ServiceBinding.For<object>(service ?? Service, contract ?? Contract());

    /// <summary>Builds a complete proposal from separate trusted permissions and candidate links.</summary>
    /// <param name="slot">Name of the enabled operation.</param>
    /// <param name="profile">Replacement authorization policy.</param>
    /// <param name="selection">Replacement route and release choice.</param>
    /// <param name="required">Replacement requirements.</param>
    /// <param name="links">Replacement proposed assignments.</param>
    /// <returns>Host metadata for a single release.</returns>
    internal static BindingPlan Plan(string slot = "route", BindingProfile? profile = null, SelectionRule? selection = null,
        IEnumerable<KeyValuePair<string, ServiceContract>>? required = null, IEnumerable<SlotLink>? links = null)
    {
        profile ??= new("policy", 1, Route, [new(Contract(), new(slot, Service, []))]);
        selection ??= new("rule", 1, Route, new("sample.route", 1), profile.Reference);
        return new("manifest", 1, profile, selection, required ?? [new(slot, Contract())], links ?? [new(slot, Service, [])]);
    }
}

/// <summary>Checks the separation between offline diagnostics, service construction and executable releases.</summary>
public sealed class EntryOperationBoundaryTests
{
    /// <summary>Protects the compiler, catalog and original article digest in both source syntaxes.</summary>
    /// <param name="format">Fixture syntax and file extension.</param>
    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public void EntryRequestRemainsOutsideExecutableReader(string format)
    {
        var source = format == "json" ? JsonSource : YamlSource;
        var compiler = new WorkflowCompiler();
        var catalog = new ReleaseCatalog(compiler);
        var compilation = compiler.Compile(source, format);
        var publication = catalog.Publish(source, format);
        Assert.Null(compilation.Plan);
        Assert.Null(publication.Release);
        foreach (var error in new[] { Assert.Single(compilation.Diagnostics), Assert.Single(publication.Diagnostics) })
        {
            Assert.Equal(("unsupported-feature", "/machine/slots"), (error.Code, error.Path));
        }

        var article = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "examples", $"publication.{format}"));
        Assert.Equal("e61850e5d100a1001e137f3c96c0540d52dd134e08f5914eede43d21188c4f68",
            catalog.Publish(article, format).Release!.Plan.Digest);
    }

    /// <summary>Compares exact service identity and the independent host policy even for compatible signatures.</summary>
    [Fact]
    public void HostPolicyCannotBeGrantedBySourceOrLink()
    {
        var other = new CapabilityRef("private.other", 1, new string('b', 64));
        var changed = new CapabilityRef(Service.Id, 1, new string('c', 64));
        var wrongRoute = new ReleaseRouteKey(Route.Scope, "other", "review", "main");
        var profile = Plan().Profile;
        var target = new ReleaseKey("sample.route", 1);
        var empty = new BindingProfile("policy", 1, Route, []);
        var extra = new SlotApproval(Contract(), new SlotLink("extra", Service, []));
        var extraPolicy = new BindingProfile("policy", 1, Route, [profile.Approvals["route"], extra]);
        var parameter = new SlotLink("route", Service, [new("policy", other)]);
        var parameterPolicy = new BindingProfile("policy", 1, Route, [new(Contract(), parameter)]);
        var single = new ServiceRegistry(Route.Scope, [Binding()]);
        var validator = new EntryOperationValidator(single);

        Reject(validator, Plan(profile: empty), "policy-violation");
        Reject(validator, Plan(profile: extraPolicy), "unexpected-slot");
        Reject(validator, Plan(profile: parameterPolicy, links: [parameter]), "policy-violation");
        Reject(validator, Plan(links: []), "missing-binding");
        Reject(validator, Plan(links: [new("route", Service, []), extra.Allowed]), "unexpected-slot");
        Reject(validator, Plan(links: [new("route", changed, [])]), "binding-mismatch");
        Reject(validator, Plan(selection: new("rule", 1, wrongRoute, target, profile.Reference)), "policy-violation");
        Reject(validator, Plan(selection: new("rule", 1, Route, target, empty.Reference)), "policy-violation");
        Reject(validator, Plan(selection: new("rule", 1, Route, new("sample.route", 2), profile.Reference)),
            "selection-mismatch", "/releases/0/version");
        Reject(new(new ServiceRegistry(new("other", "authoring"), [Binding()])), Plan(), "policy-violation");
        Reject(new(new ServiceRegistry(Route.Scope, [])), Plan(), "missing-binding");
        Reject(new(new ServiceRegistry(Route.Scope, [Binding(service: new(Service.Id, 2, Service.Digest))])),
            Plan(), "missing-binding");

        // Keep the authored ID, proposed link and registration in agreement. Only the policy denies it.
        var both = new EntryOperationValidator(new ServiceRegistry(Route.Scope, [Binding(), Binding(service: other)]));
        Reject(both, Plan(links: [new("route", other, [])]), "policy-violation", service: "private.other@1");
        Assert.Empty(both.Validate(JsonSource, "json", Plan()));
    }

    /// <summary>Refuses mismatches in the required slot, mode, typed arguments and each result descriptor.</summary>
    [Fact]
    public void MetadataMustMatchAllTypedRequirements()
    {
        const string path = "/machine/slots/route";
        var validator = new EntryOperationValidator(new ServiceRegistry(Route.Scope, [Binding()]));
        Reject(validator, Plan(required: []), "missing-contract", path);
        Reject(validator, Plan(required: [new("other", Contract())]), "missing-contract", path);
        Reject(validator, Plan(required: [new("other", Contract()), new("route", Contract())]),
            "unexpected-slot", "/machine/slots");
        Reject(validator, Plan(required: [new("route", Contract(mode: "authorize"))]), "contract-mismatch", path);
        Reject(validator, Plan(required: [new("route", Contract(outcomes: []))]), "contract-mismatch", path);

        var wrongInputType = new WorkflowDataContract<int>("args", 1, WorkflowDataRole.OperationInput,
            [], _ => new Dictionary<string, object?>(), _ => 0);
        var wrongResultType = new WorkflowDataContract<int>("answer", 1, WorkflowDataRole.OperationResult,
            [], _ => new Dictionary<string, object?>(), _ => 0);
        var changedResult = new WorkflowDataContract<string>("answer", 2, WorkflowDataRole.OperationResult,
            [], _ => new Dictionary<string, object?>(), _ => "");
        var result = Contract().Outcomes["chosen"];
        foreach (var incompatible in new[]
        {
            Contract(mode: "background"),
            Contract(input: wrongInputType),
            Contract(outcomes: [new("chosen", result), new("missing", wrongResultType)]),
            Contract(outcomes: [new("chosen", changedResult), new("missing", result)]),
            Contract(outcomes: [new("chosen", result)])
        })
        {
            var registry = new ServiceRegistry(Route.Scope, [Binding(incompatible)]);
            Reject(new(registry), Plan(), "contract-mismatch");
        }
    }

    private static void Reject(EntryOperationValidator validator, BindingPlan plan, string code,
        string path = "/releases/0/bind/route", string service = "example.assign@1")
    {
        foreach (var (text, format) in new[] { (JsonSource, "json"), (YamlSource, "yaml") })
        {
            var issue = Assert.Single(validator.Validate(text.Replace("example.assign@1", service), format, plan));
            Assert.Equal((code, path), (issue.Code, issue.Path));
            Assert.DoesNotContain("private.other", issue.Message + issue.Suggestion);
            Assert.DoesNotContain("System.", issue.Message + issue.Suggestion);
            Assert.DoesNotContain(Service.Digest, issue.Message + issue.Suggestion);
        }
    }

    /// <summary>Checks simultaneous conflicting policies without supplying a DI container or probing a descriptor.</summary>
    /// <returns>Completion of all concurrent metadata-only checks.</returns>
    [Fact]
    public async Task ConcurrentPoliciesNeverResolveTheService()
    {
        var counts = new Counts();
        var descriptor = InstrumentedBinding(Service, Contract(), counts.Resolve);
        var first = new EntryOperationValidator(new ServiceRegistry(Route.Scope, [descriptor]));
        var second = new EntryOperationValidator(new ServiceRegistry(Route.Scope, [descriptor]));
        var allowed = Plan();
        var other = new CapabilityRef("another.service", 1, Service.Digest);
        var denied = Plan(profile: new("policy", 1, Route, [new(Contract(), new("route", other, []))]));
        var drift = new EntryOperationValidator(new ServiceRegistry(Route.Scope,
            [InstrumentedBinding(new(Service.Id, 1, new string('d', 64)), Contract(), counts.Resolve)]));

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Exercise(EntryOperationValidator validator, BindingPlan policy, string? failure)
        {
            await start.Task;
            for (var index = 0; index < 32; index++)
            {
                var diagnostics = index % 2 == 0
                    ? validator.Validate(JsonSource, "json", policy)
                    : validator.Validate(YamlSource, "yaml", policy);
                if (failure == null)
                {
                    Assert.Empty(diagnostics);
                }
                else
                {
                    Assert.Equal(failure, Assert.Single(diagnostics).Code);
                }
            }
        }

        var checks = Task.WhenAll(Exercise(first, allowed, null), Exercise(second, denied, "policy-violation"),
            Exercise(first, denied, "policy-violation"), Exercise(second, allowed, null), Exercise(drift, allowed, "binding-mismatch"));
        start.SetResult();
        await checks;
        Assert.Equal((0, 0, 0, 0), counts.Observed);
    }

    // Test-only access to the lookup delegate lets the test detect a probe without changing B3 or supplying a scope.
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Constructor)]
    private static extern ServiceBinding InstrumentedBinding(CapabilityRef reference, ServiceContract contract,
        Func<IServiceProvider, object> lookup);

    private sealed class Counts
    {
        private int _resolutions;
        private int _factories;
        private int _constructors;
        private int _calls;

        /// <summary>Reads lifecycle counters after all checks have returned.</summary>
        internal (int, int, int, int) Observed => (_resolutions, _factories, _constructors, _calls);

        /// <summary>Counts a lookup even if a caller passes an empty service provider.</summary>
        /// <param name="provider">Unused lookup scope.</param>
        /// <returns>A sentinel service if validation crosses the resolution boundary.</returns>
        internal object Resolve(IServiceProvider provider)
        {
            Interlocked.Increment(ref _resolutions);
            return Create();
        }

        private Probe Create()
        {
            Interlocked.Increment(ref _factories);
            return new Probe(this);
        }

        private sealed class Probe
        {
            private readonly Counts _counts;

            /// <summary>Records construction of a synthetic service.</summary>
            /// <param name="counts">The owning test's counters.</param>
            internal Probe(Counts counts)
            {
                _counts = counts;
                Interlocked.Increment(ref _counts._constructors);
            }

            /// <summary>Records any unintended operation dispatch.</summary>
            internal void Invoke() => Interlocked.Increment(ref _counts._calls);
        }
    }
}
