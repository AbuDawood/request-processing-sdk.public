using System.Text;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Releases;
using Xunit;
using static RequestProcessing.Core.Workflow.UnitTests.Capabilities.BindingExamples;

namespace RequestProcessing.Core.Workflow.UnitTests.Capabilities;

/// <summary>Checks the portable manifest independently of DI, publisher storage and native execution.</summary>
public sealed class HostManifestTests
{
    /// <summary>Compares exact bytes and identity with a separately generated canonical JSON fixture.</summary>
    [Fact]
    public void CanonicalBytesContainOnlyThePortablePins()
    {
        // Generated independently with sorted compact JSON and hashlib, including nested descriptors.
        const string expected = """
            {"format":"workflow-host-manifest/1","id":"host","profile":{"digest":"ecea4e47a5448068662604b18efbb08bc736c5dcccd3d7843d3f207d0972d637","id":"presence","version":1},"route":{"coordinate":"attendance.presence","purpose":"review","variant":"standard"},"scope":{"catalog":"portal","environment":"test"},"selection":{"digest":"de746ebcfefeee08b3ec863a405ff78176578efa0f8c7e09cdc97b547f6008aa","id":"standard","version":1},"slots":{"route":{"binding":{"digest":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","id":"example.route-presence","version":2},"contract":{"digest":"d8c08d18c927ada4b13786b9a377d14747da1193314c77bafb3fe81bbf305fc2","id":"review.route","version":2},"input":{"digest":"731f4ee7ce5868d41bcbc1acc65c4f0190499e8746e26917de561db24df38f9c","id":"args","role":"OperationInput","version":1},"mode":"entry","outcomes":{"fallbackAssigned":{"digest":"b5cef907ae7139f4545af09adcf5b05728de25884cbb1f9dbd73c757a2b40087","id":"result","role":"OperationResult","version":1},"primaryAssigned":{"digest":"b5cef907ae7139f4545af09adcf5b05728de25884cbb1f9dbd73c757a2b40087","id":"result","role":"OperationResult","version":1}},"parameters":{"poolPolicy":{"digest":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","id":"example.presence-admins","version":1}}}},"version":1}
            """;
        var manifest = Validate(Plan());
        Assert.Equal(Encoding.UTF8.GetBytes(expected), manifest.Encode());
        Assert.Equal(new HostManifestRef(Route.Scope, "host", 1,
            "1978d2125ee032dee18e86b742cde4365da27b6b7514a29bfb3905d0073253c4"), manifest.Reference);
        var coordinate = new ReleaseRouteKey(Route.Scope, "editorial.intake", Route.Purpose, Route.Variant);
        var profile = new BindingProfile("presence", 1, coordinate, [new(Contract(), Link())]);
        var changed = Validate(Plan(profile));
        Assert.Equal("2204ac53b37364cd7f377118c2e6de5082a8cd0f1e12040fc5d684d99e67f064", changed.Profile.Digest);
        Assert.Equal("471b2f9184be897d6e871a80c98daccc1978f128b78918e6472ee3bfa6d189a0", changed.Selection.Digest);
        Assert.Equal("9ed42cc9f4d800261377afeeb6d1fb23f3089a2d18bd4097d9c94063c70ab5de", changed.Reference.Digest);
        var reversed = Contract(outcomes: Contract().Outcomes.OrderByDescending(x => x.Key, StringComparer.Ordinal));
        Assert.Equal(manifest.Encode(), Validate(Plan(required: [new("route", reversed)])).Encode());
    }

    /// <summary>Verifies that reordering and subsequent mutation cannot alter the checked manifest.</summary>
    [Fact]
    public void CollectionsAreDetachedAndOrdinal()
    {
        var parameters = new Dictionary<string, CapabilityRef> { ["z"] = Pool, ["A"] = Service };
        var links = new[] { new SlotLink("z", Service, parameters), Link(slot: "A") };
        var approvals = links.Select(link => new SlotApproval(Contract(), link)).ToList();
        var required = links.ToDictionary(link => link.Slot, _ => Contract());
        var plan = Plan(new("p", 1, Route, approvals), required: required, links: links);
        var manifest = Validate(plan);
        var bytes = manifest.Encode();
        var reversed = new[] { links[1], new SlotLink("z", Service, parameters.Reverse()) };
        Assert.Equal(bytes, Validate(Plan(new("p", 1, Route, approvals.AsEnumerable().Reverse()),
            required: required.Reverse(), links: reversed)).Encode());
        links[0] = Link();
        parameters.Clear();
        approvals.Clear();
        required.Clear();
        manifest.Encode()[0] = 0;
        Assert.Equal(bytes, manifest.Encode());
        Assert.Equal(manifest.Reference, Validate(plan).Reference);
        Assert.Equal(2, manifest.Slots["z"].Parameters.Count);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, SlotLink>)manifest.Slots).Clear());
    }

    /// <summary>Proves that every trusted policy and schema identity contributes to the digest.</summary>
    [Fact]
    public void SemanticChangesProduceDifferentPins()
    {
        var original = Validate(Plan()).Reference.Digest;
        var schema = new WorkflowDataContract<string>("args", 1, WorkflowDataRole.OperationInput,
            [new("subject", WorkflowFieldType.String)], _ => new Dictionary<string, object?>(), _ => "");
        var changes = new[]
        {
            Digest(route: new(new("other", "portal"), Route.Coordinate, Route.Purpose, Route.Variant)),
            Digest(route: new(Route.Scope, Route.Coordinate, Route.Purpose, "other")),
            Digest(profileVersion: 2), Digest(selectionVersion: 2), Digest(targetVersion: 3),
            Digest(link: Link(new(Service.Id, 3, Service.Digest))),
            Digest(link: Link(pool: new(Pool.Id, 2, Pool.Digest))),
            Digest(contract: Contract(input: schema))
        };
        Assert.DoesNotContain(original, changes);
        Assert.Equal(changes.Length, changes.Distinct().Count());
        var retained = Plan();
        Assert.Equal("unsupported-reader", Assert.Throws<BindingFailure>(() => new BindingPlan(retained.Id,
            retained.Version, retained.Profile, retained.Selection, retained.Required, retained.Links.Values,
            "workflow-host-manifest/2")).Code);
    }

    private static string Digest(ReleaseRouteKey? route = null, int profileVersion = 1, int selectionVersion = 1,
        int targetVersion = 2, SlotLink? link = null, ServiceContract? contract = null)
    {
        route ??= Route;
        link ??= Link();
        contract ??= Contract();
        var profile = new BindingProfile("presence", profileVersion, route, [new(contract, link)]);
        var rule = new SelectionRule("standard", selectionVersion, route, new("attendance.presence", targetVersion),
            profile.Reference);
        var plan = Plan(profile, rule, [new("route", contract)], [link]);
        return Validate(plan, ServiceBinding.For<object>(link.Binding, contract)).Reference.Digest;
    }
}
