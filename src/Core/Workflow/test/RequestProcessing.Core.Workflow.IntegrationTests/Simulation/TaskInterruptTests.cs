using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;
using static RequestProcessing.Core.Workflow.IntegrationTests.Simulation.HumanTaskFixture;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Prove configured permission and denial, cancellation orders, interrupted routing and closed history.</summary>
public sealed class TaskInterruptTests
{
    /// <summary>Preserves the first confirmed terminal outcome in both orders.</summary>
    /// <param name="cancelFirst">Whether cancellation wins.</param>
    /// <returns>Completes after duplicate and late input checks.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationAndApproval(bool cancelFirst)
    {
        var p = Plan(approveOnly: true);
        var revision = cancelFirst ? 10 : 11;
        var first = Fact(revision: revision);
        var second = first with
        {
            Id = "redelivery"
        };
        var changed = second with
        {
            Revision = revision + 1
        };
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p, first, second, changed, Fact(revision: revision + 1)));
        await s.DeliverAsync(s.Answer!);
        Assert.Equal("denied", await s.ReserveAsync(Attempt(s, "bob")));
        var command = Attempt(s);
        await s.ReserveAsync(command);
        if (cancelFirst)
        {
            Assert.Equal("applied", await s.FactAsync(0));
            Assert.Equal("cancelled", await s.CommitAsync(command));
        }
        else
        {
            Assert.Equal("applied", await s.CommitAsync(command));
            Assert.Equal("history", await s.FactAsync(0));
        }
        Assert.Equal("applied", await s.FactAsync(0));
        var before = s.Inspection.Trace;
        Assert.Equal("applied", await s.FactAsync(1));
        Assert.Equal("conflict", await s.FactAsync(2));
        Assert.Equal("applied", await s.FactAsync(1));
        Assert.Equal(before, s.Inspection.Trace);
        Assert.Equal(revision, s.Inspection.Trace[^1].Owner);
        Assert.Equal("history", await s.FactAsync(3));
        Assert.Equal(revision + 1, s.Inspection.Trace[^1].Owner);
        Assert.Equal(cancelFirst ? "cancelled" : "approved", s.Inspection.Trace[^1].State);
        Assert.Equal(cancelFirst ? 0 : 1, s.Inspection.Effects);
        Assert.Equal(2, s.Inspection.Applications);
    }

    /// <summary>Interrupts a resolver and rejects its delayed response.</summary>
    /// <returns>Completes after verifying terminal closure.</returns>
    [Fact]
    public async Task CancellationDuringResolution()
    {
        var p = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p, Fact(visit: 1)));
        var reply = s.Answer!;
        Assert.Equal("applied", await s.FactAsync(0));
        Assert.Equal("stale", await s.DeliverAsync(reply));
        Assert.Equal(1, s.Inspection.Applications);
        Assert.Equal("cancelled", s.Inspection.Trace[^1].State);
    }

    /// <summary>Requires an authorized producer and source even for an authored cancellation.</summary>
    /// <returns>Completes without publishing any denied wake.</returns>
    [Fact]
    public async Task ConfiguredEdgeAloneCannotGrantAuthority()
    {
        foreach (var allow in new[] { false, true })
        {
            var p = Plan(cancel: allow);
            await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p, Fact() with
            {
                Producer = Resolver
            }, Fact("accepted"), Fact("other"), Fact()));
            await s.DeliverAsync(s.Answer!);
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal("denied", await s.FactAsync(i));
            }
            Assert.Equal(allow ? "applied" : "denied", await s.FactAsync(3));
            Assert.Equal(allow ? 2 : 1, s.Inspection.Applications);
        }
    }
}
