using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Definitions.EntryExample;

namespace RequestProcessing.Core.Workflow.UnitTests.Definitions;

/// <summary>Checks the isolated profile against authoring and service-free compatibility controls.</summary>
public sealed class EntrySimulationPlanTests
{
    private readonly ServiceRegistry _registry = new(Route.Scope, [Binding()]);

    /// <summary>Compares independent sorted JSON vectors for the contract and complete linked graph in both syntaxes.</summary>
    [Fact]
    public void ReviewPreservesCanonicalDependenciesAndSeparatePolicy()
    {
        Assert.Empty(EntrySimulationPlan.Prepare(JsonSource, "json", Plan(), _registry, out var json));
        Assert.Empty(EntrySimulationPlan.Prepare(YamlSource, "yaml", Plan(), _registry, out var yaml));
        Assert.Equal("3b600684d2e441e16bd8ba722dc084d43ce3e68c4aace571cc0d8435652aad74", json!.Contract.Reference.Digest);
        Assert.Equal("3307e027fa15d888c35662db1b8ea68758e214a3ff6399ca74fbb23d23c8d0c1", json.Digest);
        Assert.Equal(json.Digest, yaml!.Digest);
        Assert.Equal(json.Manifest.Reference, yaml.Manifest.Reference);
        Assert.Equal(("ask", "route", "ready"), (yaml.RequestState, yaml.Slot, yaml.States["ask"].Transitions["chosen"]));
        var profile = new BindingProfile("policy", 2, Route, Plan().Profile.Approvals.Values);
        Assert.Empty(EntrySimulationPlan.Prepare(JsonSource, "json", Plan(profile: profile), _registry, out var other));
        Assert.Equal(json.Digest, other!.Digest);
        Assert.NotEqual(json.Manifest.Reference, other.Manifest.Reference);
        Assert.Null(new WorkflowCompiler().Compile(JsonSource, "json").Plan);
        Assert.Null(new ReleaseCatalog(new WorkflowCompiler()).Publish(YamlSource, "yaml").Release);
    }

    /// <summary>Ensures changed implementation content cannot keep the original semantic release identity.</summary>
    [Fact]
    public void OnlyReferencedDependencyContentContributesToTheDigest()
    {
        var alternate = new CapabilityRef(Service.Id, 1, new string('e', 64));
        var link = new SlotLink("route", alternate, []);
        var profile = new BindingProfile("policy", 1, Route, [new(Contract(), link)]);
        var metadata = Plan(profile: profile, links: [link]);
        var registration = Binding(service: alternate);
        Assert.Empty(EntrySimulationPlan.Prepare(JsonSource, "json", Plan(), _registry, out var original));
        Assert.Empty(EntrySimulationPlan.Prepare(JsonSource, "json", metadata,
            new ServiceRegistry(Route.Scope, [registration]), out var changed));
        Assert.NotEqual(original!.Digest, changed!.Digest);
        var other = Binding(service: new CapabilityRef("unrelated", 2, Service.Digest));
        Assert.Empty(EntrySimulationPlan.Prepare(JsonSource, "json", metadata,
            new ServiceRegistry(Route.Scope, [other, registration]), out var same));
        Assert.Equal(changed.Digest, same!.Digest);
    }

    /// <summary>Checks that every authoring failure prevents plan creation and retains its source location.</summary>
    /// <param name="before">Token in the valid fixture.</param>
    /// <param name="after">Invalid replacement.</param>
    [Theory]
    [InlineData("chosen", "Chosen")]
    [InlineData("review.route@1", "review.route@2")]
    [InlineData("example.assign@1", "another.binding@1")]
    [InlineData("sample.route", "other.route")]
    [InlineData("routing@1", "routing@0")]
    public void RejectedSourceNeverProducesAPartialGraph(string before, string after)
    {
        foreach (var (source, format) in new[] { (JsonSource, "json"), (YamlSource, "yaml") })
        {
            var text = source.Replace(before, after);
            var expected = new EntryOperationValidator(_registry).Validate(text, format, Plan());
            var actual = EntrySimulationPlan.Prepare(text, format, Plan(), _registry, out var refused);
            Assert.Null(refused);
            Assert.NotEmpty(expected);
            Assert.Equal(expected.Select(d => (d.Code, d.Path, d.Line, d.Column)),
                actual.Select(d => (d.Code, d.Path, d.Line, d.Column)));
        }
    }

    /// <summary>Refuses unapproved policy and missing or substituted historical registrations.</summary>
    [Fact]
    public void HostProposalAloneCannotAuthorizeOrReplaceABinding()
    {
        var unapproved = Plan(profile: new BindingProfile("deny", 1, Route, []));
        Assert.NotEmpty(EntrySimulationPlan.Prepare(JsonSource, "json", unapproved, _registry, out var rejected));
        Assert.Null(rejected);
        Assert.Empty(EntrySimulationPlan.Prepare(JsonSource, "json", Plan(), _registry, out var plan));
        var newer = Binding(service: new(Service.Id, 2, Service.Digest));
        plan!.Verify(new ServiceRegistry(Route.Scope, [newer, Binding()]));
        Assert.Throws<BindingFailure>(() => plan.Verify(new ServiceRegistry(Route.Scope, [newer])));
        Assert.Throws<BindingFailure>(() => plan.Verify(new ServiceRegistry(new("test", "other"), [Binding()])));
        var changed = Binding(service: new(Service.Id, 1, new string('d', 64)));
        Assert.Throws<BindingFailure>(() => plan.Verify(new ServiceRegistry(Route.Scope, [changed])));
    }
}
