using System.Text.Json.Nodes;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;

namespace RequestProcessing.Core.Workflow.IntegrationTests.PresenceSimulation;

/// <summary>Checks the presence projection independently of the simulated owner and referral host.</summary>
public sealed class PresenceProfileTests
{
    /// <summary>Permits two routing outcomes and only verified decisions from the assigned states.</summary>
    [Fact]
    public void PresenceSelectsOnlyTheApprovedReviewPaths()
    {
        var profile = PresenceProfile.Load();
        var plan = profile.Plan;
        Assert.Equal(new ReleaseKey("attendance.presence", 2), plan.Manifest.Target);
        Assert.Equal(300, profile.RejectReasonMax);
        Assert.Equal("example.presence-admins", plan.Policy.PoolPolicy!.Id);
        Assert.Equal(1, plan.Policy.PoolPolicy.Version);
        Assert.Equal(new[] { "approve", "reject" }, plan.Policy.Enabled);
        Assert.Empty(plan.Policy.Inbound);
        Assert.Equal(new[] { "attendance.decide-presence", "example.authorize-presence", "example.route-presence" },
            profile.Scripts.Select(s => s.Producer.Id).Order(StringComparer.Ordinal));
        Assert.All(profile.Scripts, s => Assert.Equal(2, s.Producer.Version));
        Assert.Equal(new[] { "approved", "fallback", "primary", "rejected", "routing" }, plan.States.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("routing", plan.Start);
        Assert.Equal("primary", plan.States["routing"].Transitions["primaryAssigned"]);
        Assert.Equal("fallback", plan.States["routing"].Transitions["fallbackAssigned"]);
        foreach (var assigned in new[] { "primary", "fallback" })
        {
            Assert.Equal("approved", plan.States[assigned].Transitions["ownerApproved"]);
            Assert.Equal("rejected", plan.States[assigned].Transitions["ownerRejected"]);
        }
        Assert.Equal(6, plan.Sources.Count);
        Assert.True(plan.States["approved"].IsTerminal);
        Assert.True(plan.States["rejected"].IsTerminal);
    }

    /// <summary>Refuses a changed release even when the replacement binding belongs to another valid example.</summary>
    [Fact]
    public void SelectedReleaseCannotBroadenTheApprovedPolicy()
    {
        var source = PresenceProfile.Read("review");
        var catalogue = PresenceProfile.Read("catalogue");
        Refuse(release => release["bind"]!["decide"] = "attendance.decide-permission@2");
        Refuse(release => release["with"]!["route"]!["poolPolicy"] = "example.device-admins@1");
        Refuse(release => release["with"]!["decide"]!["allowReturn"] = true);
        Refuse(release => release["with"]!["decide"]!["rejectReasonMax"] = 301);
        Refuse(release => release["timers"] = JsonNode.Parse("""{"deadline":{"elapsed":"PT24H"}}"""));

        void Refuse(Action<JsonNode> change)
        {
            var copy = source.DeepClone().AsObject();
            var release = copy["releases"]!.AsArray().Single(r => (string?)r!["id"] == "attendance.presence")!;
            change(release);
            Assert.Throws<InvalidDataException>(() => PresenceProfile.Prepare(copy, catalogue));
        }
    }

    /// <summary>Refuses drift in any administrator grant prerequisite or exclusion.</summary>
    /// <param name="field">Pool rule removed from the independent catalogue.</param>
    [Theory]
    [InlineData("permission")]
    [InlineData("scope")]
    [InlineData("exclude")]
    public void EveryPoolRestrictionIsRequired(string field)
    {
        var catalogue = PresenceProfile.Read("catalogue");
        catalogue["poolPolicies"]!["example.presence-admins@1"]!.AsObject().Remove(field);
        Assert.Throws<InvalidDataException>(() => PresenceProfile.Prepare(PresenceProfile.Read("review"), catalogue));
    }

    /// <summary>Rejects a script replaced under the same producer name and version before opening a host.</summary>
    /// <returns>Completes when the simulator reports the exact mismatched binding.</returns>
    [Fact]
    public async Task ChangedOwnerDigestCannotStartThePinnedPlan()
    {
        var profile = PresenceProfile.Load();
        var owner = profile.Scripts.Single(s => s.Contract.Mode == "interactive");
        var changed = owner with
        {
            Producer = new CapabilityRef(owner.Producer.Id, owner.Producer.Version, new string('0', 64))
        };
        var scenario = new TaskScenario(WorkflowCoreTaskSimulator.Preview(profile.Plan), "subject", 9,
            profile.Scripts.Replace(owner, changed), [], [], [], []);
        var failure = await Assert.ThrowsAsync<BindingFailure>(async () =>
        {
            await using var session = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        });
        Assert.Equal("binding-mismatch", failure.Code);
    }
}
