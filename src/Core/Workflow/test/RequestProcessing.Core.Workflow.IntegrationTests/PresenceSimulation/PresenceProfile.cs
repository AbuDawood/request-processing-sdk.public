using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;

namespace RequestProcessing.Core.Workflow.IntegrationTests.PresenceSimulation;

/// <summary>Projects the presence example into the private task simulator's supported subset.</summary>
/// <param name="Plan">Validated routing, assignment and decision graph.</param>
/// <param name="Scripts">Only the three approved synthetic service versions.</param>
/// <param name="RejectReasonMax">Host limit in Unicode scalars, independent of the wire byte limit.</param>
internal sealed record PresenceProfile(TaskSimulationPlan Plan, ImmutableArray<TaskScript> Scripts, int RejectReasonMax)
{
    private const string Family = "attendance.presence";

    /// <summary>Reads the versioned examples copied by the test project.</summary>
    /// <returns>A checked profile ready for a private Workflow Core session.</returns>
    internal static PresenceProfile Load() => Prepare(Read("review"), Read("catalogue"));

    /// <summary>Reads a fresh source tree so mutation checks cannot affect another session.</summary>
    /// <param name="name">Example filename without the JSON extension.</param>
    /// <returns>The independent example document.</returns>
    internal static JsonObject Read(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "examples", name + ".json")))!.AsObject();

    /// <summary>Checks the selected policy before narrowing the shared machine to this simulation.</summary>
    /// <param name="review">Shared human review definition and releases.</param>
    /// <param name="catalogue">Independently approved bindings, contracts and pool rules.</param>
    /// <returns>The pinned subset, or a failure before any native host is started.</returns>
    internal static PresenceProfile Prepare(JsonObject review, JsonObject catalogue)
    {
        var source = review.DeepClone().AsObject();
        var release = source["releases"]!.AsArray().Single(r =>
            (string?)r!["id"] == Family && (int)r!["version"]! == 2)!.DeepClone();
        source["releases"] = new JsonArray(release);
        var profile = catalogue["profiles"]![Family]!;
        var poolPolicy = catalogue["poolPolicies"]!["example.presence-admins@1"]!;
        Check(profile, new
        {
            machine = "human-review@2",
            approvedBindings = release["bind"],
            enabledTimers = Array.Empty<string>(),
            decision = new
            {
                rejectReasonMax = PresenceScenario.ReasonLimit,
                allowReturn = false
            },
            eligibleRoutes = new[] { "primaryAssigned", "fallbackAssigned" },
            poolPolicy = "example.presence-admins@1"
        }, "presence profile");
        var poolRules = new
        {
            permission = "Presence.Decide",
            scope = "OrganizationalUnit",
            exclude = new[] { "subject", "requester" }
        };
        Check(poolPolicy, poolRules, "pool");
        var options = release["with"]!.AsObject();
        Check(options["decide"], profile["decision"]!, "decision parameters");
        var limit = (int)options["decide"]!["rejectReasonMax"]!;
        options.Remove("decide");
        ProjectMachine(source["machine"]!.AsObject());
        var contracts = catalogue["contracts"]!;
        Check(contracts["review.route@2"]!["complete"], profile["eligibleRoutes"]!, "routes");
        Check(contracts["review.route@2"]!["assignmentTypes"],
            new
            {
                primaryAssigned = "User",
                fallbackAssigned = "CandidatePool"
            }, "assignment kinds");
        Check(contracts["review.access@2"]!["answers"], new[] { "allowed", "denied", "unavailable" }, "access");
        Check(contracts["review.decide@2"]!["actions"], new[] { "approve", "reject", "return" }, "commands");
        Check(contracts["review.decide@2"]!["facts"], new[] { "ownerApproved", "ownerRejected", "ownerReturned" }, "owner facts");

        var route = new ReleaseRouteKey(new("test", "portal"), "presence", "review", "standard");
        var pool = Pin("example.presence-admins", 1, poolRules);
        SlotApproval[] approvals = [
            Approve("route", "example.route-presence", "entry", ["primaryAssigned", "fallbackAssigned"], [new("poolPolicy", pool)]),
            Approve("access", "example.authorize-presence", "authorize", ["allowed", "denied"], []),
            Approve("decide", "attendance.decide-presence", "interactive", ["ownerApproved", "ownerRejected"], [])
        ];
        var allowed = new BindingProfile("presence", 1, route, approvals);
        var selection = new SelectionRule("presence", 1, route, new(Family, 2), allowed.Reference);
        var bindings = new BindingPlan("presence", 1, allowed, selection,
            approvals.Select(a => KeyValuePair.Create(a.Allowed.Slot, a.Contract)), approvals.Select(a => a.Allowed));
        var scripts = approvals.Select(a => new TaskScript(a.Allowed.Binding, a.Contract)).ToImmutableArray();
        var registry = new ServiceRegistry(route.Scope, scripts.Select(s => ServiceBinding.For<object>(s.Producer, s.Contract)));
        using var services = new ServiceCollection().AddSingleton(registry).AddSingleton(new object()).BuildServiceProvider();
        var manifest = new BindingValidator(registry).Validate(services, bindings);
        var policy = new TaskPolicy(manifest.Reference, [new("primaryAssigned", "User"), new("fallbackAssigned", "CandidatePool")],
            [new("approve", "ownerApproved"), new("reject", "ownerRejected")], ["approve", "reject"], [], pool);
        var errors = TaskSimulationPlan.Prepare(source.ToJsonString(), "json", bindings, policy, registry, out var plan);
        return plan == null
            ? throw new InvalidDataException(string.Join(", ", errors.Select(e => e.Code + " at " + e.Path)))
            : new PresenceProfile(plan, scripts, limit);

        SlotApproval Approve(string slot, string producer, string mode, string[] outcomes, KeyValuePair<string, CapabilityRef>[] parameters)
        {
            var contract = "review." + slot;
            Check(catalogue["bindings"]![producer + "@2"], contract + "@2", slot);
            var definition = contracts[contract + "@2"]!;
            Check(definition["mode"], mode, contract);
            var service = new ServiceContract(contract, 2, mode, Text(WorkflowDataRole.OperationInput),
                outcomes.Select(o => KeyValuePair.Create<string, WorkflowDataContract>(o, Text(WorkflowDataRole.OperationResult))));
            return new SlotApproval(service, new SlotLink(slot, Pin(producer, 2, service.Reference.Digest), parameters));
        }
    }

    private static void ProjectMachine(JsonObject machine)
    {
        Check(machine["id"], "human-review", "machine");
        Check(machine["version"], 2, "machine revision");
        Check(machine["start"], "routing", "entry");
        var slots = machine["slots"]!.AsObject();
        slots.Remove("remind");
        slots.Remove("escalate");
        var actions = machine["tasks"]!["review"]!["actions"]!.AsArray();
        Check(actions, new[] { "approve", "reject", "return" }, "actions");
        actions.RemoveAt(2);

        var states = machine["states"]!.AsObject();
        foreach (var name in new[] { "transferring", "deferred", "correction", "cancelled" })
        {
            states.Remove(name);
        }
        var routes = states["routing"]!["when"]!.AsObject();
        routes.Remove("assignmentChanged");
        Check(routes, new
        {
            primaryAssigned = "primary",
            fallbackAssigned = "fallback"
        }, "destinations");
        states["primary"]!.AsObject().Remove("timers");
        foreach (var name in new[] { "primary", "fallback" })
        {
            Check(states[name]!["when"], new
            {
                assignmentChanged = "routing"
            }, name);
            states[name]!.AsObject().Remove("when");
        }

        // Only an assigned reviewer can issue a command. Neither a raw fact nor a routing wait may settle it.
        var decisions = machine["interrupts"]!.AsArray().Single(i => i!["when"]!["ownerApproved"] != null)!.DeepClone();
        Check(decisions["when"], new
        {
            ownerApproved = "approved",
            ownerRejected = "rejected",
            ownerReturned = "correction"
        }, "outcomes");
        decisions["when"]!.AsObject().Remove("ownerReturned");
        var assigned = decisions["from"]!.AsArray().Where(n => (string?)n is "primary" or "fallback");
        decisions["from"] = new JsonArray(assigned.Select(n => n!.DeepClone()).ToArray());
        machine["interrupts"] = new JsonArray(decisions);
    }

    private static void Check(JsonNode? actual, object expected, string field)
    {
        if (!JsonNode.DeepEquals(actual, JsonSerializer.SerializeToNode(expected)))
        {
            throw new InvalidDataException("Unexpected presence fixture " + field);
        }
    }

    private static CapabilityRef Pin(string id, int version, object definition) =>
        new(id, version, Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            id,
            version,
            definition
        }))));

    private static WorkflowDataContract<string> Text(WorkflowDataRole role) => new("presence.text", 1, role,
        [new("value", WorkflowFieldType.String, Maximum: 4 * PresenceScenario.ReasonLimit)],
        value => new Dictionary<string, object?> { ["value"] = value }, fields => (string)fields["value"]!);
}
