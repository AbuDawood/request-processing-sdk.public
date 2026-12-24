using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;
using static RequestProcessing.Core.Workflow.IntegrationTests.Simulation.HumanTaskFixture;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Race separate hosts, change pins and registrations, stop observation and assert disposal.</summary>
public sealed class TaskIsolationTests
{
    /// <summary>Keeps equal graph names on independent hosts and reproduces the normalized trace.</summary>
    /// <returns>Completes after all hosts are stopped.</returns>
    [Fact]
    public async Task ParallelScenariosAndReplay()
    {
        var p = Plan();
        async Task<TaskInspection> RunOne(bool pool)
        {
            var session = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p) with
            {
                Answers = [Answer(pool: pool)]
            });
            await using (session)
            {
                Assert.Equal("applied", await session.DeliverAsync(session.Answer!));
                var a = Attempt(session);
                await session.ReserveAsync(a);
                await session.CommitAsync(a);
            }
            Assert.True(session.Inspection.Disposed);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ViewAsync("alice"));
            return session.Inspection;
        }
        var runs = await Task.WhenAll(RunOne(true), RunOne(false), RunOne(true));
        Assert.Contains(runs[0].Trace, x => x.State == "pool");
        Assert.Contains(runs[1].Trace, x => x.State == "individual");
        Assert.Equal(runs[0].Trace.ToArray(), runs[2].Trace.ToArray());
        Assert.DoesNotContain("original", System.Text.Json.JsonSerializer.Serialize(runs[0]));
    }

    /// <summary>Refuses drift and ambiguous registration while selecting the exact older producer.</summary>
    /// <returns>Completes after checking the observed producer pin.</returns>
    [Fact]
    public async Task OnlyPinnedScriptsCanRun()
    {
        var p = Plan();
        var script = Scenario(p);
        var pins = script.Expected;
        foreach (var altered in new[]{pins with {Policy="wrong"},pins with {Version="2"},pins with {Definition="x"},
            pins with {Release="changed"},pins with {Manifest=pins.Manifest with {Scope=new("wrong","scope")}}})
        {
            await Assert.ThrowsAsync<BindingFailure>(() => WorkflowCoreTaskSimulator.OpenAsync(p, script with { Expected = altered }));
        }
        var resolver = script.Scripts.Single(x => x.Producer == Resolver);
        var v2 = resolver with
        {
            Producer = new("resolver", 2, new string('e', 64))
        };
        await Assert.ThrowsAsync<BindingFailure>(() => WorkflowCoreTaskSimulator.OpenAsync(p, script with { Scripts = script.Scripts.Add(resolver) }));
        await Assert.ThrowsAsync<BindingFailure>(() => WorkflowCoreTaskSimulator.OpenAsync(p, script with { Scripts = script.Scripts.Replace(resolver, v2) }));
        await using var session = await WorkflowCoreTaskSimulator.OpenAsync(p, script with
        {
            Scripts = script.Scripts.Add(v2)
        });
        Assert.Equal(Resolver, session.Answer!.Intent.Producer);
    }

    /// <summary>Stops safely on failed observation without business cancellation.</summary>
    /// <returns>Completes after testing absence, deadline and caller cancellation.</returns>
    [Fact]
    public async Task NoEvidenceNoInvocation()
    {
        var p = Plan();
        var script = Scenario(p);
        await using var missing = await WorkflowCoreTaskSimulator.OpenAsync(p, script with
        {
            MissingSubscription = true
        });
        await using var expired = await WorkflowCoreTaskSimulator.OpenAsync(p, script, TimeSpan.Zero);
        await using var cancelled = await WorkflowCoreTaskSimulator.OpenAsync(p, script, token: new CancellationToken(true));
        Assert.Equal(SimulationStatus.Inconclusive, missing.Inspection.Status);
        Assert.Equal(SimulationStatus.Inconclusive, expired.Inspection.Status);
        Assert.Equal(SimulationStatus.Cancelled, cancelled.Inspection.Status);
        Assert.All(new[] { missing, expired, cancelled }, x => Assert.Equal(0, x.Inspection.ResolverCalls));
    }
}
