using System.Collections.Immutable;
using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Definitions;
using RequestProcessing.Core.Workflow.Operations;
using RequestProcessing.Core.Workflow.Releases;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;
using Xunit.Abstractions;
using static RequestProcessing.Core.Workflow.IntegrationTests.Simulation.EntryFixture;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Supplies two equivalent syntaxes and a host policy independent of each authored document.</summary>
internal static class EntryFixture
{
    private const string RoutingJson = """
        {"language":"workflow/1","machine":{"id":"routing","version":1,"start":"ask",
         "slots":{"route":"review.route@1"},"states":{"ask":{"request":"route","when":{"chosen":"ready","missing":"hold"}},
         "ready":{"end":true},"hold":{"end":true}}},"releases":[{"id":"sample.route","version":1,
         "use":"routing@1","bind":{"route":"example.assign@1"}}]}
        """;

    private const string RoutingYaml = """
        language: workflow/1
        machine:
          id: routing
          version: 1
          start: ask
          states:
            hold: { end: true }
            ready: { end: true }
            ask: { request: route, when: { missing: hold, chosen: ready } }
          slots: { route: review.route@1 }
        releases: [{ bind: { route: example.assign@1 }, use: routing@1, version: 1, id: sample.route }]
        """;

    private const string PickJson = """
        {"releases":[{"bind":{"assign":"example.assign@1"},"version":1,"use":"pick@3","id":"sample.route"}],
         "machine":{"states":{"done":{"end":true},"choose":{"when":{"missing":"idle","chosen":"done"},"request":"assign"},
         "idle":{"when":{"submit":"choose","again":"idle"}}},
         "slots":{"assign":"review.route@1"},"start":"idle","version":3,"id":"pick"},"language":"workflow/1"}
        """;

    private const string PickYaml = """
        language: workflow/1
        machine:
          id: pick
          start: idle
          version: 3
          slots: { assign: review.route@1 }
          states:
            idle: { when: { again: idle, submit: choose } }
            choose: { request: assign, when: { chosen: done, missing: idle } }
            done: { end: true }
        releases: [{ id: sample.route, version: 1, use: pick@3, bind: { assign: example.assign@1 } }]
        """;

    /// <summary>Declares the synthetic subject input.</summary>
    internal static WorkflowDataContract<string> Input
    {
        get;
    } = new("subject", 1, WorkflowDataRole.OperationInput,
        [new("ref", WorkflowFieldType.String, Minimum: 1, Maximum: 16)],
        value => new Dictionary<string, object?> { ["ref"] = value }, fields => (string)fields["ref"]!);

    /// <summary>Declares the bounded reviewer reference required by chosen.</summary>
    internal static WorkflowDataContract<string> Chosen
    {
        get;
    } = new("choice", 1, WorkflowDataRole.OperationResult,
        [new("reviewer", WorkflowFieldType.String, Minimum: 1, Maximum: 8)],
        value => new Dictionary<string, object?> { ["reviewer"] = value }, fields => (string)fields["reviewer"]!);

    /// <summary>Declares the integer reason code used only by missing.</summary>
    internal static WorkflowDataContract<long> Missing
    {
        get;
    } = new("absence", 1, WorkflowDataRole.OperationResult,
        [new("code", WorkflowFieldType.Integer, Minimum: 1, Maximum: 3)],
        value => new Dictionary<string, object?> { ["code"] = value }, fields => (long)fields["code"]!);

    /// <summary>Creates an approved scenario without any business registration.</summary>
    /// <param name="repeat">Selects the signal-driven revisit graph.</param>
    /// <param name="yaml">Selects YAML instead of JSON.</param>
    /// <param name="coordinate">Trusted policy selector independent of the authored document.</param>
    /// <returns>A checked plan with exact typed requirements and outcome readers.</returns>
    internal static EntrySimulationPlan Prepare(bool repeat = false, bool yaml = false, string coordinate = "article")
    {
        var route = new ReleaseRouteKey(new("test", "authoring"), coordinate, "review", "main");
        var contract = new ServiceContract("review.route", 1, "entry", Input, [new("chosen", Chosen), new("missing", Missing)]);
        var link = new SlotLink(repeat ? "assign" : "route", new("example.assign", 1, new string('a', 64)), []);
        var profile = new BindingProfile("policy", 1, route, [new(contract, link)]);
        var rule = new SelectionRule("rule", 1, route, new("sample.route", 1), profile.Reference);
        var metadata = new BindingPlan("manifest", 1, profile, rule, [new(link.Slot, contract)], [link]);
        var registry = new ServiceRegistry(route.Scope, [ServiceBinding.For<object>(link.Binding, contract)]);
        var source = repeat ? (yaml ? PickYaml : PickJson) : (yaml ? RoutingYaml : RoutingJson);
        Assert.Empty(EntrySimulationPlan.Prepare(source, yaml ? "yaml" : "json", metadata, registry, out var plan));
        return plan!;
    }

    /// <summary>Produces the positive typed result.</summary>
    /// <param name="id">Synthetic reference to retain in the answer.</param>
    /// <returns>The named response for the chosen edge.</returns>
    internal static EntryOperationResult Choose(string id = "R-42") =>
        EntryOperationResult.From(new OperationResult<string>("chosen", Chosen, id));

    /// <summary>Produces the negative result using a different local type.</summary>
    /// <returns>The named absence result.</returns>
    internal static EntryOperationResult Absent() => EntryOperationResult.From(new OperationResult<long>("missing", Missing, 2));

    /// <summary>Supplies one script and the synthetic input for a reviewed plan.</summary>
    /// <param name="plan">Exact entry checks.</param>
    /// <param name="answers">Scripted answers in invocation order.</param>
    /// <returns>A private scenario with no external implementation.</returns>
    internal static EntryScenario<string> Scenario(EntrySimulationPlan plan, params EntryOperationResult[] answers) =>
        new(WorkflowCoreEntrySimulator.Preview(plan), Input.Capture("S-17"),
            [new EntryScript(plan.Producer, plan.Contract, answers.ToImmutableArray())]);
}

/// <summary>Observes actual native subscriptions, outcome edges and successor pointers.</summary>
/// <param name="output">Test evidence sink for synthetic occurrence identities.</param>
public sealed class NativeEntryOperationTests(ITestOutputHelper output)
{
    /// <summary>Checks both typed outcomes and rejects an editor signal bearing an outcome name.</summary>
    /// <param name="yaml">Source syntax choice.</param>
    /// <param name="chosen">Whether to return a positive answer.</param>
    /// <returns>Completes after verifying the linked terminal on the isolated host.</returns>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task OnlyTheVerifiedAnswerSelectsTheNativeEdge(bool yaml, bool chosen)
    {
        var plan = Prepare(yaml: yaml);
        var scenario = Scenario(plan, chosen ? Choose() : Absent());
        Assert.Equal(WorkflowCoreEntrySimulator.Preview(Prepare(yaml: !yaml)), scenario.Expected);
        await using var run = await new WorkflowCoreEntrySimulator().OpenAsync(plan, scenario);
        Assert.Equal(SimulationStatus.Waiting, run.Current.Status);
        var initial = Assert.Single(run.Current.Observations);
        Assert.Equal("route", Assert.Single(initial.Issued));
        var intent = Assert.IsType<EntryOperationContext>(run.Pending);
        Assert.Equal((run.RunId, initial.VisitId), (intent.RunId, intent.VisitId));
        Assert.Equal(scenario.Expected.DefinitionId, run.Current.Evidence.DefinitionId);
        Assert.Equal("0", run.Current.Evidence.StateSteps["ask"]);
        Assert.Equal("1", run.Current.Evidence.StateSteps["hold"]);
        Assert.Equal("2", run.Current.Evidence.StateSteps["ready"]);
        Assert.Equal(SimulationStatus.Failed, (await run.SignalAsync(intent.VisitId, "chosen")).Status);
        Assert.Equal(0, run.InvocationCount);
        Assert.Same(intent, run.Pending);
        var reply = Assert.IsType<EntryReply>(await run.InvokeAsync(intent.OperationId));
        Assert.Equal(1, run.DisposedServices);
        Assert.Empty(run.Receipts);
        Assert.Equal(SimulationStatus.Waiting, run.Current.Status);
        var receipt = Assert.IsType<EntryReceipt>(await run.DeliverAsync(reply));
        Assert.Null(run.Pending);
        Assert.Equal(SimulationStatus.Completed, run.Current.Status);
        var terminal = run.Current.Observations[1];
        Assert.Equal(chosen ? "ready" : "hold", terminal.State);
        Assert.Equal(receipt.Successor, terminal.VisitId);
        Assert.NotEqual(initial.VisitId, terminal.VisitId);
        Assert.Equal(scenario.Scripts[0].Answers[0].Digest, receipt.Reply.Result.Digest);
        if (chosen)
        {
            Assert.Equal("R-42", reply.Result.Read(Chosen).Payload.Read());
        }
        else
        {
            Assert.Equal(2L, reply.Result.Read(Missing).Payload.Read());
        }

        output.WriteLine($"Native {run.InstanceId} {intent.RequestPath} {intent.VisitId} {intent.OperationId} " +
            $"{reply.Result.Outcome} {reply.Result.Digest} -> {terminal.State} {receipt.Successor}");
    }

    /// <summary>Re-enters the request from a real signal, with an independent operation on each occurrence.</summary>
    /// <param name="yaml">Syntax to execute.</param>
    /// <returns>Completes after observing a distinct second operation and the terminal pointer.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOldAnswerCannotCompleteAnotherVisit(bool yaml)
    {
        var plan = Prepare(true, yaml);
        var scenario = Scenario(plan, Absent(), Choose());
        Assert.Equal(WorkflowCoreEntrySimulator.Preview(Prepare(true, !yaml)), scenario.Expected);
        await using var run = await new WorkflowCoreEntrySimulator().OpenAsync(plan, scenario);
        Assert.Null(run.Pending);
        var initial = run.Current.Observations[0];
        await run.SignalAsync(initial.VisitId, "submit");
        var first = run.Pending!;
        var absent = (await run.InvokeAsync(first.OperationId))!;
        var earlier = await run.DeliverAsync(absent);
        Assert.Equal("idle", run.Current.Observations[^1].State);
        Assert.Equal(SimulationStatus.StaleVisit, (await run.SignalAsync(initial.VisitId, "submit")).Status);
        await run.SignalAsync(earlier!.Successor, "submit");
        var second = run.Pending!;
        Assert.NotEqual(first.VisitId, second.VisitId);
        Assert.NotEqual(first.OperationId, second.OperationId);
        Assert.Same(earlier, await run.DeliverAsync(absent));
        Assert.Same(second, run.Pending);
        var chosen = (await run.InvokeAsync(second.OperationId))!;
        await Assert.ThrowsAsync<BindingFailure>(() => run.DeliverAsync(absent with { OperationId = second.OperationId }));
        Assert.Same(second, run.Pending);
        await run.DeliverAsync(chosen);
        Assert.Equal(new[] { "idle", "choose", "idle", "choose", "done" }, run.Current.Observations.Select(v => v.State));
        Assert.Distinct(run.Current.Observations.Select(v => v.VisitId));
        Assert.Equal((2, 2, 2), (run.InvocationCount, run.DisposedServices, run.Receipts.Count));
        output.WriteLine($"Repeat {run.InstanceId} {first.OperationId} {second.OperationId} " +
            string.Join(" ", run.Current.Observations.Select(v => v.VisitId)));
    }
}
