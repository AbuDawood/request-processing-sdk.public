using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Supplies deterministic scripts for a neutral editorial review.</summary>
internal static class HumanTaskFixture
{
    private const string Source = """
        language: workflow/1
        machine:
          id: review
          version: 1
          start: routing
          slots: {route: assignment@1, access: eligibility@1, decide: decision@1}
          tasks:
            review:
              assignments: {person: {type: User}, team: {type: CandidatePool}}
              actions: [approve, reject]
              resolve: route
              authorize: access
              request: decide
          states:
            routing:
              task: {use: review}
              request: route
              when: {single: individual, group: pool, changed: routing}
            individual:
              task: {use: review, assignment: person}
              when: {changed: routing, pause: idle}
            pool:
              task: {use: review, assignment: team}
              when: {changed: routing, pause: idle}
            idle: {when: {resume: routing}}
            approved: {end: true}
            rejected: {end: true}
            cancelled: {end: true}
          interrupts:
            - from: [individual, pool]
              when: {accepted: approved, declined: rejected}
            - from: [routing, individual, pool]
              when: {cancel: cancelled}
        releases:
          - id: demo
            version: 1
            use: review@1
            bind: {route: resolver@1, access: grants@1, decide: owner@1}
            with: {route: {poolPolicy: team@1}}
        """;

    /// <summary>Identifies the only authorized owner of a cancellation.</summary>
    internal static readonly CapabilityRef Owner = new("owner", 1, new string('a', 64));

    /// <summary>Identifies the assignment service.</summary>
    internal static readonly CapabilityRef Resolver = new("resolver", 1, new string('b', 64));

    private static WorkflowDataContract<string> Schema(WorkflowDataRole role) => new("text", 1, role,
        [new("value", WorkflowFieldType.String, Minimum: 1, Maximum: 64)],
        s => new Dictionary<string, object?> { ["value"] = s }, d => (string)d["value"]!);

    private static ServiceContract Contract(string name, string mode, params string[] results) =>
        new(name, 1, mode, Schema(WorkflowDataRole.OperationInput),
            results.Select(x => KeyValuePair.Create<string, WorkflowDataContract>(x, Schema(WorkflowDataRole.OperationResult))));

    /// <summary>Links the sample with its independent host policies.</summary>
    /// <param name="cancel">Whether this fixture accepts cancellation.</param>
    /// <param name="approveOnly">Limit actions to approval.</param>
    /// <returns>Checked graph.</returns>
    internal static TaskSimulationPlan Plan(bool cancel = true, bool approveOnly = false)
    {
        var route = new ReleaseRouteKey(new("test", "editorial"), "editor", "review", "main");
        var pool = new CapabilityRef("team", 1, new string('c', 64));
        SlotApproval[] approvals = [
            new(Contract("assignment","entry","single","group"),new SlotLink("route",Resolver,[new("poolPolicy",pool)])),
            new(Contract("eligibility","authorize","allowed","denied"),new SlotLink("access",new("grants",1,new string('d',64)),[])),
            new(Contract("decision","interactive","accepted","declined"),new SlotLink("decide",Owner,[]))];
        var profile = new BindingProfile("policy", 1, route, approvals);
        var selection = new SelectionRule("rule", 1, route, new("demo", 1), profile.Reference);
        var bindings = new BindingPlan("host", 1, profile, selection, approvals.Select(x => KeyValuePair.Create(x.Allowed.Slot, x.Contract)), approvals.Select(x => x.Allowed));
        var registry = new ServiceRegistry(route.Scope, approvals.Select(x => ServiceBinding.For<object>(x.Allowed.Binding, x.Contract)));
        var rules = new List<FactRule> { new("idle", "resume", Owner, FactKind.External) };
        foreach (var state in new[] { "routing", "individual", "pool" })
        {
            rules.Add(new(state, "changed", Resolver, FactKind.Reassignment));
            if (cancel)
            {
                rules.Add(new(state, "cancel", Owner, FactKind.Cancellation));
            }
            if (state != "routing")
            {
                rules.Add(new(state, "pause", Owner, FactKind.External));
            }
        }
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        services.AddSingleton(new object());
        using var provider = services.BuildServiceProvider();
        var manifest = new BindingValidator(registry).Validate(provider, bindings);
        var policy = new TaskPolicy(manifest.Reference, [new("single", "User"), new("group", "CandidatePool")],
            [new("approve", "accepted"), new("reject", "declined")], approveOnly ? ["approve"] : ["approve", "reject"], rules.ToImmutableArray(), pool);
        var errors = TaskSimulationPlan.Prepare(Source, "yaml", bindings, policy, registry, out var plan);
        return plan ?? throw new InvalidOperationException(string.Join(",", errors.Select(x => x.Code + " at " + x.Path)));
    }

    /// <summary>Describes a deterministic target for a scripted resolver.</summary>
    /// <param name="revision">Assignment revision.</param>
    /// <param name="pool">Select a pool instead of a single person.</param>
    /// <returns>Matching outcome and assignment.</returns>
    internal static ResolverAnswer Answer(long revision = 3, bool pool = true) => new(pool ? "group" : "single",
        new AssignmentEvidence("A" + revision, revision, pool ? "CandidatePool" : "User", pool ? "team" : "alice", DateTimeOffset.UnixEpoch, "initial"));

    /// <summary>Provides a complete private host with independent policy snapshots.</summary>
    /// <param name="plan">Verified release.</param>
    /// <param name="facts">Ordered external fact fixtures.</param>
    /// <returns>Synthetic scripts only.</returns>
    internal static TaskScenario Scenario(TaskSimulationPlan plan, params TaskFact[] facts) => new(
        WorkflowCoreTaskSimulator.Preview(plan), "writer", 9,
        plan.Bindings.Links.Select(x => new TaskScript(x.Value.Binding, plan.Bindings.Required[x.Key])).ToImmutableArray(),
        [Answer(), Answer(4, false)], [[new("alice","team",["approve","reject"]),new("bob","team",["approve","reject"]),
        new("writer","team",["approve"]),new("alice","alice",["approve"])],[new("bob","team",["reject"])]],
        [new()], facts.ToImmutableArray());

    /// <summary>Creates an exact decision for the first actionable visit.</summary>
    /// <param name="session">Original run.</param>
    /// <param name="actor">Reviewer handle.</param>
    /// <returns>Revision-bound request.</returns>
    internal static DecisionAttempt Attempt(HumanTaskSession session, string actor = "alice") =>
        new(actor + "1", actor, actor == "alice" ? "approve" : "reject", session.Run, 2, 1, 3, 9, "original");

    /// <summary>Addresses an external input to a scripted subject and visit.</summary>
    /// <param name="name">Authored fact.</param>
    /// <param name="visit">Expected occurrence.</param>
    /// <param name="revision">Evidence revision.</param>
    /// <param name="activation">Expected round.</param>
    /// <returns>A trusted script entry.</returns>
    internal static TaskFact Fact(string name = "cancel", int visit = 2, long revision = 10, int activation = 1) =>
        new(name + visit + revision, name, name == "changed" ? Resolver : Owner, visit, activation, revision, "writer");
}
