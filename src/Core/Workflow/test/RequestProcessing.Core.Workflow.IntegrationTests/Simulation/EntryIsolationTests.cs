using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;
using static RequestProcessing.Core.Workflow.IntegrationTests.Simulation.EntryFixture;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Checks fail-closed private host selection and independent execution with colliding logical names.</summary>
public sealed class EntryIsolationTests
{
    /// <summary>Changing only a selector changes policy and translation while preserving operation intent.</summary>
    [Fact]
    public void CoordinateOnlyChangesDependentPins()
    {
        var plan = Prepare();
        var other = Prepare(coordinate: "Article");
        var first = WorkflowCoreEntrySimulator.Preview(plan);
        var second = WorkflowCoreEntrySimulator.Preview(other);
        Assert.NotEqual(first.Manifest.Digest, second.Manifest.Digest);
        Assert.NotEqual(first.DefinitionId, second.DefinitionId);
        Assert.Equal(first.ReleaseDigest, second.ReleaseDigest);
        var run = Guid.Parse("c740ca90-dd0f-42bd-837f-e9d566fdab08");
        var input = Input.Capture("S-17");
        var one = new Operations.EntryOperation<string>(plan, run, "visit", input);
        var two = new Operations.EntryOperation<string>(other, run, "visit", input);
        Assert.Equal(one.Context.OperationId, two.Context.OperationId);
        Assert.Equal(one.Input.Digest, two.Input.Digest);
    }

    /// <summary>Holds both private instances at the same logical step and exchanges their replies.</summary>
    /// <returns>Completes after opposite routes terminate on their respective native hosts.</returns>
    [Fact]
    public async Task ParallelRunsCanOnlyConsumeTheirOwnAnswers()
    {
        var plan = Prepare();
        var simulator = new WorkflowCoreEntrySimulator();
        var sessions = await Task.WhenAll(simulator.OpenAsync(plan, Scenario(plan, Choose())),
            simulator.OpenAsync(plan, Scenario(plan, Absent())));
        await using var a = sessions[0];
        await using var b = sessions[1];
        Assert.NotEqual(a.RunId, b.RunId);
        Assert.NotEqual(a.InstanceId, b.InstanceId);
        Assert.NotEqual(a.Pending!.VisitId, b.Pending!.VisitId);
        Assert.Equal(a.Current.Evidence.DefinitionId, b.Current.Evidence.DefinitionId);
        var first = (await a.InvokeAsync(a.Pending.OperationId))!;
        var second = (await b.InvokeAsync(b.Pending.OperationId))!;
        await Assert.ThrowsAsync<BindingFailure>(() => a.DeliverAsync(second));
        await Assert.ThrowsAsync<BindingFailure>(() => b.DeliverAsync(first));
        await Task.WhenAll(a.DeliverAsync(first), b.DeliverAsync(second));
        Assert.Equal("ready", a.Current.Observations[^1].State);
        Assert.Equal("hold", b.Current.Observations[^1].State);
        Assert.Equal((1, 1, 1, 1), (a.InvocationCount, a.DisposedServices, b.InvocationCount, b.DisposedServices));
    }

    /// <summary>Verifies every expected pin before startup and refuses duplicate or missing implementation versions.</summary>
    /// <returns>Completes when only the exact historical script has answered.</returns>
    [Fact]
    public async Task RetainedImplementationRunsBesideANewerVersionWithoutFallback()
    {
        var plan = Prepare();
        var simulator = new WorkflowCoreEntrySimulator();
        var scenario = Scenario(plan, Choose());
        var old = scenario.Scripts[0];
        var newer = old with
        {
            Producer = new CapabilityRef(old.Producer.Id, 2, new string('b', 64)),
            Answers = [Absent()]
        };
        var drift = old with
        {
            Producer = new CapabilityRef(old.Producer.Id, 1, new string('b', 64))
        };
        var pins = scenario.Expected;
        Assert.Equal("1", pins.DefinitionVersion);
        foreach (var text in new[] { "0", "-1", "+1", " 1", "1 ", "١", "1.0", "2147483648", "1\0" })
        {
            await Assert.ThrowsAsync<BindingFailure>(() =>
                simulator.OpenAsync(plan, scenario with
                {
                    Expected = pins with
                    {
                        DefinitionVersion = text
                    }
                }));
        }
        foreach (var wrong in new[]
        {
            pins with { ReleaseDigest = new string('a', 64) },
            pins with { DefinitionId = "unverified" },
            pins with { DefinitionVersion = "2" },
            pins with { DefinitionVersion = "01" },
            pins with { DefinitionVersion = "rev-A7" },
            pins with { Manifest = pins.Manifest with { Scope = new("foreign", "authoring") } },
            pins with { Manifest = pins.Manifest with { Digest = new string('b', 64) } }
        })
        {
            await Assert.ThrowsAsync<BindingFailure>(() => simulator.OpenAsync(plan, scenario with { Expected = wrong }));
        }

        var contract = new ServiceContract("review.route", 2, "entry", Input, plan.Contract.Outcomes);
        var incompatible = new WorkflowDataContract<int>("subject", 1, WorkflowDataRole.OperationInput,
            Input.Fields.Values, _ => new Dictionary<string, object?> { ["ref"] = "S-17" }, _ => 17);
        var changed = new ServiceContract("review.route", 1, "entry", incompatible, plan.Contract.Outcomes);
        foreach (var wrong in new[]
        {
            scenario with { Scripts = [] },
            scenario with { Scripts = [old, old] },
            scenario with { Scripts = [newer] },
            scenario with { Scripts = [drift] },
            scenario with { Scripts = [old with { Contract = contract }] },
            scenario with { Scripts = [old with { Contract = changed }] }
        })
        {
            await Assert.ThrowsAsync<BindingFailure>(() => simulator.OpenAsync(plan, wrong));
        }

        var otherInput = new WorkflowDataContract<string>("subject", 2, WorkflowDataRole.OperationInput,
            Input.Fields.Values, value => new Dictionary<string, object?> { ["ref"] = value },
            fields => (string)fields["ref"]!);
        await Assert.ThrowsAsync<WorkflowDataException>(() =>
            simulator.OpenAsync(plan, scenario with
            {
                Input = otherInput.Capture("S-17")
            }));

        await using var run = await simulator.OpenAsync(plan, scenario with
        {
            Scripts = [newer, old]
        });
        var answer = (await run.InvokeAsync(run.Pending!.OperationId))!;
        Assert.Equal(old.Producer, answer.Producer);
        await run.DeliverAsync(answer);
        Assert.Equal("ready", run.Current.Observations[^1].State);
    }

    /// <summary>Exercises time limits, cancellation, missing fixtures and disposal at a live wait.</summary>
    /// <returns>Completes when no missing evidence or cancelled command has invoked a service.</returns>
    [Fact]
    public async Task MissingEvidenceNeverAuthorizesInvocation()
    {
        var plan = Prepare();
        var simulator = new WorkflowCoreEntrySimulator();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await using var cancelled = await simulator.OpenAsync(plan, Scenario(plan, Choose()), stop.Token);
        Assert.Equal(SimulationStatus.Cancelled, cancelled.Current.Status);
        Assert.Null(cancelled.Pending);
        await using var timeout = await new WorkflowCoreEntrySimulator(TimeSpan.Zero).OpenAsync(plan, Scenario(plan, Choose()));
        Assert.Equal(SimulationStatus.Inconclusive, timeout.Current.Status);
        Assert.Empty(timeout.Current.Observations);
        Assert.Null(timeout.Pending);
        await using var waiting = await simulator.OpenAsync(plan, Scenario(plan));
        var id = waiting.Pending!.OperationId;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.InvokeAsync(id, stop.Token));
        Assert.Null(await waiting.InvokeAsync(id));
        Assert.Equal(0, waiting.InvocationCount + timeout.InvocationCount + cancelled.InvocationCount);
        Assert.Single(waiting.Current.Observations);
        await waiting.DisposeAsync();
        Assert.Null(waiting.Pending);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.InvokeAsync(id));
    }
}
