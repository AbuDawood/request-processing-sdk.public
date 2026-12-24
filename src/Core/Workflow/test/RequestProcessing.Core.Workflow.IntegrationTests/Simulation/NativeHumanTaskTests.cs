using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;
using static RequestProcessing.Core.Workflow.IntegrationTests.Simulation.HumanTaskFixture;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Check individual and pool waits, late resolver replies, eligibility, re-entry and repeatable inspection.</summary>
public sealed class NativeHumanTaskTests
{
    /// <summary>Rejects a superseded answer even though the same task survives the routing loop.</summary>
    /// <returns>Completes after a new private resolution.</returns>
    [Fact]
    public async Task RoutingReentryRejectsStaleAssignment()
    {
        var plan = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(plan, Scenario(plan, Fact("changed", 1, 4)));
        var old = s.Answer!;
        Assert.Empty(await s.ViewAsync("alice"));
        Assert.Equal("applied", await s.FactAsync(0));
        Assert.Equal("stale", await s.DeliverAsync(old));
        var fresh = s.Answer!;
        Assert.Equal(4, fresh.Intent.MinimumRevision);
        Assert.Equal(old.Intent.Activation, fresh.Intent.Activation);
        Assert.NotEqual(old.Intent.Operation, fresh.Intent.Operation);
        Assert.Equal("applied", await s.DeliverAsync(fresh));
        Assert.Equal("applied", await s.DeliverAsync(fresh));
        Assert.Equal(2, s.Inspection.ResolverCalls);
        Assert.Equal(2, s.Inspection.Applications);
        Assert.Empty(await s.ViewAsync("bob"));
        Assert.Equal("approve", Assert.Single(await s.ViewAsync("alice")));
    }

    /// <summary>Keeps the shared task open when access is revoked and excludes the requester.</summary>
    /// <returns>Completes after a colleague's rejection.</returns>
    [Fact]
    public async Task ViewDoesNotReserveOrSurviveRevocation()
    {
        var p = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p));
        Assert.Equal("applied", await s.DeliverAsync(s.Answer!));
        var view = s.Inspection;
        Assert.NotEmpty(await s.ViewAsync("alice"));
        Assert.NotEmpty(await s.ViewAsync("bob"));
        Assert.Empty(await s.ViewAsync("writer"));
        Assert.Empty(await s.ViewAsync("unknown"));
        Assert.Equal(view, s.Inspection);
        await s.AdvanceAccessAsync();
        Assert.Equal("denied", await s.ReserveAsync(Attempt(s)));
        var decision = Attempt(s, "bob");
        Assert.Equal("reserved", await s.ReserveAsync(decision));
        Assert.Equal("applied", await s.CommitAsync(decision));
        Assert.Equal("rejected", s.Inspection.Trace[^1].State);
    }

    /// <summary>Re-entry after departure replaces the activation even for the same target.</summary>
    /// <returns>Completes with the original round unable to act.</returns>
    [Fact]
    public async Task NewRoundRetiresOldAuthority()
    {
        var p = Plan();
        var script = Scenario(p, Fact("pause", 2, 9), Fact("resume", 3, 9, 0)) with
        {
            Answers = [Answer(), Answer()]
        };
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, script);
        await s.DeliverAsync(s.Answer!);
        await s.FactAsync(0);
        await s.FactAsync(1);
        Assert.Equal(2, s.Answer!.Intent.Activation);
        await s.DeliverAsync(s.Answer);
        Assert.Equal("conflict", await s.ReserveAsync(Attempt(s)));
        Assert.Equal("reserved", await s.ReserveAsync(Attempt(s) with
        {
            Activation = 2,
            Visit = 5
        }));
    }

    /// <summary>Shows an unresolved issue without granting an empty pool.</summary>
    /// <returns>Completes without manufacturing a decision.</returns>
    [Fact]
    public async Task EmptyPoolIsNotActionable()
    {
        var p = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p) with
        {
            Access = []
        });
        await s.DeliverAsync(s.Answer!);
        Assert.Equal("no-eligible-actor", s.Inspection.Issue);
        Assert.Empty(await s.ViewAsync("alice"));
        Assert.Equal(SimulationStatus.Waiting, s.Inspection.Status);
    }

    /// <summary>Separates rejected foreign and stale replies from conflicting evidence requiring intervention.</summary>
    /// <returns>Completes with no decision granted under an inconsistent assignment.</returns>
    [Fact]
    public async Task ForeignAndConflictingEvidenceCannotAdvance()
    {
        var plan = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(plan, Scenario(plan));
        var reply = s.Answer!;
        Assert.Equal("stale", await s.DeliverAsync(reply with
        {
            Intent = reply.Intent with
            {
                Run = Guid.NewGuid()
            }
        }));
        Assert.Equal("stale", await s.DeliverAsync(reply with
        {
            Intent = reply.Intent with
            {
                InputDigest = "wrong"
            }
        }));
        Assert.Equal("applied", await s.DeliverAsync(reply));
        Assert.Equal("conflict", await s.DeliverAsync(reply with
        {
            Assignment = reply.Assignment with
            {
                Target = "different"
            }
        }));
        Assert.Equal("assignment-conflict", s.Inspection.Issue);
        Assert.Empty(await s.ViewAsync("alice"));
        Assert.Equal(1, s.Inspection.Applications);
    }

    /// <summary>Checks stale resolver revisions after a newer authority change.</summary>
    /// <returns>Completes with a retained unresolved task.</returns>
    [Fact]
    public async Task RevisionFloorPreventsOldAssignments()
    {
        var p = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p, Fact("changed", 1, 7)));
        await s.FactAsync(0);
        Assert.Equal("stale", await s.DeliverAsync(s.Answer!));
        Assert.Empty(await s.ViewAsync("alice"));
        Assert.Equal("assignment-stale", s.Inspection.Trace[^1].Issue);
    }
}
