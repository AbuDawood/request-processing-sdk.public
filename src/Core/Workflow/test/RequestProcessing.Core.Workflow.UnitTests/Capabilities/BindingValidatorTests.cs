using System.Globalization;
using System.Text.Json;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Capabilities.BindingExamples;

namespace RequestProcessing.Core.Workflow.UnitTests.Capabilities;

/// <summary>Supplies synthetic, independently replaceable route, service and approval metadata for neutral checks.</summary>
internal static class BindingExamples
{
    /// <summary>Names the local presence fixture.</summary>
    internal static ReleaseRouteKey Route { get; } = new(new("test", "portal"), "attendance.presence", "review", "standard");

    /// <summary>Identifies the retained service version.</summary>
    internal static CapabilityRef Service { get; } = new("example.route-presence", 2, new string('a', 64));

    /// <summary>Identifies the approved presence policy snapshot.</summary>
    internal static CapabilityRef Pool { get; } = new("example.presence-admins", 1, new string('b', 64));

    /// <summary>Builds one exact link and its required pool policy.</summary>
    /// <param name="service">Optional replacement for the registered service.</param>
    /// <param name="pool">Optional replacement policy.</param>
    /// <param name="slot">Slot to bind.</param>
    /// <returns>A detached route proposal.</returns>
    internal static SlotLink Link(CapabilityRef? service = null, CapabilityRef? pool = null, string slot = "route") =>
        new(slot, service ?? Service, [new("poolPolicy", pool ?? Pool)]);

    /// <summary>Declares the synthetic routing operation with independently versioned schemas.</summary>
    /// <param name="version">Operation revision.</param>
    /// <param name="mode">Permitted use.</param>
    /// <param name="input">Replacement argument schema.</param>
    /// <param name="outcomes">Replacement named results.</param>
    /// <returns>A trusted routing contract.</returns>
    internal static ServiceContract Contract(int version = 2, string mode = "entry", WorkflowDataContract? input = null,
        IEnumerable<KeyValuePair<string, WorkflowDataContract>>? outcomes = null) =>
        new("review.route", version, mode, input ?? new WorkflowDataContract<string>("args", 1,
            WorkflowDataRole.OperationInput, [], _ => new Dictionary<string, object?>(), _ => ""),
            outcomes ?? new Dictionary<string, WorkflowDataContract>
            {
                ["primaryAssigned"] = Result(),
                ["fallbackAssigned"] = Result()
            });

    /// <summary>Defines the result schema used by both synthetic routing outcomes.</summary>
    /// <returns>A minimal typed evidence descriptor.</returns>
    internal static WorkflowDataContract Result() => new WorkflowDataContract<string>("result", 1,
        WorkflowDataRole.OperationResult, [], _ => new Dictionary<string, object?>(), _ => "");

    /// <summary>Assembles independent host permissions, machine requirements and publisher assignments.</summary>
    /// <param name="profile">Replacement trusted approvals.</param>
    /// <param name="selection">Independent rule, defaulting to the profile route.</param>
    /// <param name="required">Enabled contracts, defaulting to the routing contract.</param>
    /// <param name="links">Proposed links, defaulting to the approved version.</param>
    /// <returns>A candidate that still requires validation.</returns>
    internal static BindingPlan Plan(BindingProfile? profile = null, SelectionRule? selection = null,
        IEnumerable<KeyValuePair<string, ServiceContract>>? required = null, IEnumerable<SlotLink>? links = null)
    {
        profile ??= new("presence", 1, Route, [new(Contract(), Link())]);
        selection ??= new("standard", 1, profile.Route, new("attendance.presence", 2), profile.Reference);
        return new("host", 1, profile, selection, required ?? [new("route", Contract())], links ?? [Link()]);
    }

    /// <summary>Runs the neutral check with controlled services, separate from the real DI integration.</summary>
    /// <param name="plan">Candidate declarations.</param>
    /// <param name="bindings">Explicit deployment overrides.</param>
    /// <returns>The verified manifest for the synthetic deployment.</returns>
    internal static HostManifest Validate(BindingPlan plan, params ServiceBinding[] bindings)
    {
        var registry = new ServiceRegistry(plan.Profile.Route.Scope,
            bindings.Length == 0 ? [ServiceBinding.For<object>(Service, Contract())] : bindings);
        return new BindingValidator(registry).Validate(new TestScope(registry), plan);
    }

    private sealed class TestScope(ServiceRegistry registry) : IServiceProvider
    {
        /// <summary>Supplies only the controlled registry and a synthetic adapter.</summary>
        /// <param name="serviceType">Required collection type.</param>
        /// <returns>The requested fixture or null for any unknown type.</returns>
        public object? GetService(Type serviceType) => serviceType == typeof(IEnumerable<ServiceRegistry>)
            ? new[] { registry } : serviceType == typeof(IEnumerable<object>) ? new[] { new object() } : null;
    }
}

/// <summary>Exercises typed slot and policy checks independently of authored service syntax.</summary>
public sealed class BindingValidatorTests
{
    /// <summary>Refuses malformed names, versions and semantic digests instead of normalizing them.</summary>
    [Fact]
    public void IdentitiesAreWholeOrdinalNamesAndExactRevisions()
    {
        var digest = Service.Digest;
        Assert.Equal(999999999, new CapabilityRef(new string('a', 80), 999999999, digest).Version);
        foreach (var name in new[] { "", "1router", "A@1", "bad\n", "α", new string('a', 81) })
        {
            Assert.Equal("invalid-name", Assert.Throws<BindingFailure>(() => new CapabilityRef(name, 1, digest)).Code);
        }
        foreach (var version in new[] { 0, -1, 1000000000 })
        {
            Assert.Throws<BindingFailure>(() => new CapabilityRef("router", version, digest));
        }
        Assert.Throws<BindingFailure>(() => new CapabilityRef("router", 1, digest.ToUpperInvariant()));
        Assert.Throws<BindingFailure>(() => new CapabilityRef("router", 1, digest[1..]));
        Assert.Throws<BindingFailure>(() => new CapabilityRef("router", 1, new string('z', 64)));
    }

    /// <summary>Refuses duplicate slots, results, parameters, approvals and conflicting registration metadata.</summary>
    [Fact]
    public void DuplicatesCannotOverwriteAnEarlierMeaning()
    {
        Assert.Throws<BindingFailure>(() => Plan(links: [Link(), Link()]));
        Assert.Throws<BindingFailure>(() => Plan(required: [new("route", Contract()), new("route", Contract())]));
        Assert.Throws<BindingFailure>(() => Contract(outcomes: [new("a", Result()), new("a", Result())]));
        Assert.Throws<BindingFailure>(() => new SlotLink("route", Service, [new("p", Pool), new("p", Pool)]));
        Assert.Throws<BindingFailure>(() => new BindingProfile("p", 1, Route, [new(Contract(), Link()), new(Contract(), Link())]));
        var installed = ServiceBinding.For<object>(Service, Contract());
        Assert.Equal("duplicate-binding", Assert.Throws<BindingFailure>(() =>
            new ServiceRegistry(Route.Scope, [installed, installed])).Code);
        Assert.Equal("contract-conflict", Assert.Throws<BindingFailure>(() => new ServiceRegistry(Route.Scope,
            [installed, ServiceBinding.For<object>(new("other", 1, Service.Digest), Contract(mode: "interactive"))])).Code);
    }

    /// <summary>Applies the five fixture substitutions to typed slots without compiling the service-bearing graph.</summary>
    /// <param name="id">Mutation identifier in the version-one negative fixture.</param>
    /// <param name="coordinate">Trusted coordinate for the affected release.</param>
    /// <param name="slot">Required operation under test.</param>
    /// <param name="approved">Exact service name authorized by the unmodified fixture.</param>
    [Theory]
    [InlineData("N19", "profile.device-registration", "access", "example.authorize-device")]
    [InlineData("N20", "attendance.permission", "remind", "example.remind-manager")]
    [InlineData("N21", "attendance.permission", "access", "example.authorize-permission")]
    [InlineData("N36", "profile.device-registration", "route", "example.route-device")]
    [InlineData("N37", "attendance.permission", "route", "example.route-permission")]
    public void ReferenceMutationRejectsOnlyTheChangedLink(string id, string coordinate, string slot, string approved)
    {
        using var cases = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "cases", "invalid.json")));
        var mutation = cases.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetString() == id);
        var route = new ReleaseRouteKey(Route.Scope, coordinate, "review", "standard");
        var contract = slot switch
        {
            "access" => new ServiceContract("review.access", 2, "authorize", Contract().Input,
                [new("allowed", Result()), new("denied", Result()), new("unavailable", Result())]),
            "remind" => new ServiceContract("review.remind", 2, "background", Contract().Input, []),
            _ => Contract()
        };
        var authorized = new CapabilityRef(approved, 2, Service.Digest);
        var policy = new CapabilityRef(coordinate == "attendance.permission" ? "example.attendance-follow-up" : "example.device-admins",
            1, Pool.Digest);
        var allowed = new SlotLink(slot, authorized, slot == "route" ? [new("poolPolicy", policy)] : []);
        var profile = new BindingProfile(coordinate, 1, route, [new(contract, allowed)]);
        var rule = new SelectionRule("review", 1, route, new(coordinate, 2), profile.Reference);
        BindingPlan Candidate(params SlotLink[] links) => Plan(profile, rule, [new(slot, contract)], links);
        var original = ServiceBinding.For<object>(authorized, contract);
        Assert.Equal(authorized, Validate(Candidate(allowed), original).Slots[slot].Binding);
        var expected = mutation.GetProperty("expected").GetString()!;
        if (mutation.GetProperty("op").GetString() == "remove")
        {
            Refuse(expected, slot == "route" ? Candidate(new SlotLink(slot, authorized, [])) : Candidate(), original);
            return;
        }

        var value = mutation.GetProperty("value").GetString()!.Split('@');
        var replacement = new CapabilityRef(value[0], int.Parse(value[1], CultureInfo.InvariantCulture), Pool.Digest);
        if (slot == "route")
        {
            Refuse(expected, Candidate(Link(authorized, replacement)), original);
            return;
        }
        var advertised = slot == "remind" ? new ServiceContract("review.escalate", 2, "background", Contract().Input,
            [new("transferApplied", Result())]) : contract;
        Refuse(expected, Candidate(new SlotLink(slot, replacement, [])), original, ServiceBinding.For<object>(replacement, advertised));
    }

    /// <summary>Rejects missing or unauthorized routes with a matching contract control.</summary>
    [Fact]
    public void ContractMatchDoesNotConferProfilePermission()
    {
        Assert.Equal(Service, Validate(Plan()).Slots["route"].Binding);
        Refuse("missing-binding", Plan(links: []));
        Refuse("missing-binding", Plan(links: [Link(slot: "Route")]));
        Refuse("missing-binding", Plan(links: [Link(new("absent", 2, Service.Digest))]));
        Refuse("unexpected-slot", Plan(links: [Link(), Link(slot: "orphan")]));
        Refuse("binding-mismatch", Plan(links: [Link(new(Service.Id, Service.Version, Pool.Digest))]));
        var other = new CapabilityRef("example.route-permission", 2, Service.Digest);
        var swapped = Plan(links: [Link(other)]);
        Refuse("contract-mismatch", swapped, ServiceBinding.For<object>(other, Contract(3)));
        Refuse("policy-violation", swapped, ServiceBinding.For<object>(other, Contract()));
        var different = new BindingProfile("other", 1, Route, [new(Contract(), Link())]);
        Refuse("policy-violation", Plan(profile: different, selection: Plan().Selection));
        var wrong = new ReleaseRouteKey(Route.Scope, Route.Coordinate, "other", Route.Variant);
        Refuse("policy-violation", Plan(selection: new("s", 1, wrong, Plan().Selection.Target, Plan().Profile.Reference)));
    }

    /// <summary>Refuses wrong or missing pools, a changed policy digest and extra parameters.</summary>
    [Fact]
    public void PoolMustBeExactlyTheApprovedPolicy()
    {
        Refuse("policy-violation", Plan(links: [Link(pool: new("example.attendance-follow-up", 1, Pool.Digest))]));
        Refuse("policy-violation", Plan(links: [Link(pool: new(Pool.Id, Pool.Version, Service.Digest))]));
        Refuse("policy-violation", Plan(links: [new("route", Service, [])]));
        Refuse("policy-violation", Plan(links: [new("route", Service, [new("poolPolicy", Pool), new("extra", Pool)])]));
        Assert.Equal(Pool, Validate(Plan()).Slots["route"].Parameters["poolPolicy"]);
    }

    /// <summary>Checks role, revision, mode, CLR binding, outcome coverage and same-revision descriptor drift.</summary>
    [Fact]
    public void TypedRequirementsAreExact()
    {
        Assert.Throws<BindingFailure>(() => Contract(input: Result()));
        Assert.Throws<BindingFailure>(() => Contract(outcomes: [new("a", Contract().Input)]));
        Assert.Throws<BindingFailure>(() => Contract(mode: "unknown"));
        var wrongType = new WorkflowDataContract<int>("args", 1, WorkflowDataRole.OperationInput, [],
            _ => new Dictionary<string, object?>(), _ => 0);
        Assert.Equal(Contract().Input.Digest, wrongType.Digest);
        var wrongResult = new WorkflowDataContract<int>("result", 1, WorkflowDataRole.OperationResult, [],
            _ => new Dictionary<string, object?>(), _ => 0);
        Assert.Equal(Result().Digest, wrongResult.Digest);
        foreach (var contract in new[]
        {
            Contract(3), Contract(mode: "authorize"), Contract(input: wrongType),
            Contract(input: Input("args", 2)), Contract(input: Input("other", 1)),
            Contract(outcomes: [new("primaryAssigned", Result())]),
            Contract(outcomes: [new("primaryAssigned", wrongResult), new("fallbackAssigned", Result())]),
            Contract(outcomes: [new("primaryAssigned", Result()), new("fallbackAssigned", Result()), new("extra", Result())])
        })
        {
            Refuse("contract-mismatch", Plan(required: [new("route", contract)]));
        }
        var original = Contract(input: Input("args", 1, 1));
        var deployment = ServiceBinding.For<object>(Service, original);
        var profile = new BindingProfile("p", 1, Route, [new(original, Link())]);
        Validate(Plan(profile, required: [new("route", original)]), deployment);
        var changed = Contract(input: Input("args", 1, 2));
        Refuse("contract-mismatch", Plan(profile, required: [new("route", changed)]), deployment);
        var bounded = Contract(input: Input("args", 1, 1, 5));
        Refuse("contract-mismatch", Plan(profile, required: [new("route", bounded)]), deployment);
    }

    private static WorkflowDataContract Input(string name, int version, long? value = null, long? maximum = null) =>
        new WorkflowDataContract<string>(name, version, WorkflowDataRole.OperationInput,
            value is null ? [] : [new("round", WorkflowFieldType.Integer, Maximum: maximum, Default: new(value))],
            _ => new Dictionary<string, object?>(), _ => "");

    private static void Refuse(string code, BindingPlan plan, params ServiceBinding[] bindings) =>
        Assert.Equal(code, Assert.Throws<BindingFailure>(() => Validate(plan, bindings)).Code);
}
