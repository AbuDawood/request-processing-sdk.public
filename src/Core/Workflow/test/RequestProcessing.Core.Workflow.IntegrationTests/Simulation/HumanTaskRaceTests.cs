using RequestProcessing.Core.Workflow.Capabilities;
using RequestProcessing.Core.Workflow.HumanTasks;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;
using static RequestProcessing.Core.Workflow.IntegrationTests.Simulation.HumanTaskFixture;

namespace RequestProcessing.Core.Workflow.IntegrationTests.Simulation;

/// <summary>Force both reservation orders, duplicate deliveries and lost reply recovery on real native waits.</summary>
public sealed class HumanTaskRaceTests
{
    /// <summary>Forces both decision orders and keeps the loser away from the owner.</summary>
    /// <param name="winner">First permitted reviewer.</param>
    /// <param name="terminal">Expected outcome.</param>
    /// <returns>Completes after replaying the winning command.</returns>
    [Theory]
    [InlineData("alice", "approved")]
    [InlineData("bob", "rejected")]
    public async Task OnePoolWinner(string winner, string terminal)
    {
        var p = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p));
        await s.DeliverAsync(s.Answer!);
        var first = Attempt(s, winner);
        var second = Attempt(s, winner == "bob" ? "alice" : "bob");
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var competed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Submit()
        {
            var result = await s.ReserveAsync(first);
            reserved.SetResult();
            await competed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("reserved", result);
            Assert.Equal("applied", await s.CommitAsync(first));
        }
        var work = Submit();
        await reserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("conflict", await s.ReserveAsync(second));
        Assert.Equal("reserved", await s.ReserveAsync(first));
        Assert.Equal("conflict", await s.ReserveAsync(first with
        {
            Input = "changed"
        }));
        competed.SetResult();
        await work;
        Assert.Equal("applied", await s.ReserveAsync(first));
        Assert.Equal("applied", await s.CommitAsync(first));
        Assert.Null(await s.LookupAsync(second.Actor, first.Id));
        Assert.Empty(await s.ViewAsync(second.Actor));
        Assert.Equal(terminal, s.Inspection.Trace[^1].State);
        Assert.Equal((1, 1, 2), (s.Inspection.OwnerCalls, s.Inspection.Effects, s.Inspection.Applications));
    }

    /// <summary>Recovers the exact owner effect without a second invocation.</summary>
    /// <param name="hidden">Require notification after a missing receipt.</param>
    /// <returns>Completes after a duplicate delivery.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostAcknowledgementHoldsReservation(bool hidden)
    {
        var p = Plan();
        var notice = Fact("accepted");
        var collision = Fact(revision: 11) with
        {
            Id = notice.Id
        };
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p, Fact(), collision) with
        {
            Decisions = [new(false, true, hidden) { Notification = notice }]
        });
        await s.DeliverAsync(s.Answer!);
        var a = Attempt(s);
        await s.ReserveAsync(a);
        Assert.Equal("uncertain", await s.CommitAsync(a));
        Assert.Equal("uncertain", await s.CommitAsync(a));
        Assert.Equal("pending", await s.FactAsync(0));
        Assert.Equal("conflict", await s.ReserveAsync(Attempt(s, "bob")));
        Assert.Equal("denied", await s.ReconcileAsync("bob", a.Id));
        if (hidden)
        {
            Assert.Equal("uncertain", await s.ReconcileAsync("alice", a.Id));
        }
        Assert.Equal("applied", await s.ReconcileAsync("alice", a.Id, hidden));
        Assert.Equal("applied", await s.ReconcileAsync("alice", a.Id, true));
        Assert.Equal("applied", await s.ReconcileAsync("alice", a.Id));
        Assert.Equal("conflict", await s.FactAsync(1));
        Assert.Equal("conflict", await s.FactAsync(0));
        Assert.Equal(10, s.Inspection.Trace[^1].Owner);
        Assert.Equal((1, 1, 2), (s.Inspection.OwnerCalls, s.Inspection.Effects, s.Inspection.Applications));
    }

    /// <summary>Rejects a contradictory notification before and after authorized receipt lookup.</summary>
    /// <param name="field">The notification field that differs from the committed decision.</param>
    /// <returns>Completes with one confirmed decision and no second invocation.</returns>
    [Theory]
    [InlineData("subject")]
    [InlineData("producer")]
    [InlineData("visit")]
    [InlineData("activation")]
    [InlineData("revision")]
    [InlineData("outcome")]
    [InlineData("id")]
    public async Task ConflictingOwnerNoticeCannotSettleTheHold(string field)
    {
        var p = Plan();
        var notice = Fact("accepted");
        var changed = field switch
        {
            "subject" => notice with { Subject = "other" },
            "producer" => notice with { Producer = Resolver },
            "visit" => notice with { Visit = 1 },
            "activation" => notice with { Activation = 2 },
            "revision" => notice with { Revision = 11 },
            "outcome" => notice with { Name = "declined" },
            "id" => notice with { Id = " " },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p) with
        {
            Decisions = [new(false, true) { Notification = changed }]
        });
        await s.DeliverAsync(s.Answer!);
        var attempt = Attempt(s);
        Assert.Equal("reserved", await s.ReserveAsync(attempt));
        Assert.Equal("uncertain", await s.CommitAsync(attempt));
        Assert.Equal("conflict", await s.ReconcileAsync("alice", attempt.Id, true));
        Assert.Equal("uncertain", await s.CommitAsync(attempt));
        Assert.Equal("conflict", await s.ReserveAsync(Attempt(s, "bob")));
        Assert.Equal(1, s.Inspection.Applications);
        Assert.Equal("applied", await s.ReconcileAsync("alice", attempt.Id));
        Assert.Equal("conflict", await s.ReconcileAsync("alice", attempt.Id, true));
        Assert.Equal("approved", s.Inspection.Trace[^1].State);
        Assert.Equal((1, 1, 2), (s.Inspection.OwnerCalls, s.Inspection.Effects, s.Inspection.Applications));
    }

    /// <summary>Checks a delayed original notification against the committed decision after later owner history.</summary>
    /// <returns>Completes after a replay with no change to the terminal visit or the latest revision.</returns>
    [Fact]
    public async Task DelayedOwnerNoticePreservesLaterHistory()
    {
        var p = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p, Fact(revision: 11)));
        await s.DeliverAsync(s.Answer!);
        var attempt = Attempt(s);
        Assert.Equal("reserved", await s.ReserveAsync(attempt));
        Assert.Equal("applied", await s.CommitAsync(attempt));
        Assert.Equal("history", await s.FactAsync(0));
        var before = s.Inspection.Trace;
        Assert.Equal("denied", await s.ReconcileAsync("bob", attempt.Id, true));
        Assert.Equal("applied", await s.ReconcileAsync("alice", attempt.Id, true));
        Assert.Equal("applied", await s.ReconcileAsync("alice", attempt.Id, true));
        Assert.Equal(before, s.Inspection.Trace);
        Assert.Equal(11, s.Inspection.Trace[^1].Owner);
        Assert.Equal((1, 1, 2), (s.Inspection.OwnerCalls, s.Inspection.Effects, s.Inspection.Applications));
    }

    /// <summary>Separates a definitive refusal from business rejection.</summary>
    /// <returns>Completes after the eligible colleague decides.</returns>
    [Fact]
    public async Task RefusalReleasesTheReservation()
    {
        var p = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p) with
        {
            Decisions = [new(true), new()]
        });
        await s.DeliverAsync(s.Answer!);
        var a = Attempt(s);
        Assert.Equal("conflict", await s.ReserveAsync(a with
        {
            Owner = 8
        }));
        Assert.Equal("conflict", await s.ReserveAsync(a with
        {
            Assignment = 2
        }));
        await s.ReserveAsync(a);
        Assert.Equal("refused", await s.CommitAsync(a));
        Assert.Equal("pool", s.Inspection.Trace[^1].State);
        var b = Attempt(s, "bob");
        await s.ReserveAsync(b);
        Assert.Equal("applied", await s.CommitAsync(b));
        Assert.Equal("rejected", s.Inspection.Trace[^1].State);
    }

    /// <summary>Separates new decision authority from subsequent historical reads.</summary>
    /// <returns>Completes after checking target changes, conflicting grants and revoked history.</returns>
    [Fact]
    public async Task ReceiptPermissionIsIndependentAndTargetSpecific()
    {
        var p = Plan();
        var allowed = new TaskGrant("alice", "team", ["approve"]);
        var submit = allowed with
        {
            ReadReceipt = false
        };
        var script = Scenario(p) with
        {
            Access = [[submit], [allowed], [allowed with { Target = "other" }], [allowed, submit], []]
        };
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, script);
        await s.DeliverAsync(s.Answer!);
        var a = Attempt(s);
        Assert.Equal("reserved", await s.ReserveAsync(a));
        Assert.Equal("applied", await s.CommitAsync(a));
        Assert.Equal("denied", await s.CommitAsync(a));
        Assert.Null(await s.LookupAsync("alice", a.Id));
        await s.AdvanceAccessAsync();
        Assert.Equal(new DecisionAudit("alice", "team", 3, "approve", "applied", "accepted"), await s.AuditAsync("alice", a.Id));
        for (var i = 0; i < 3; i++)
        {
            await s.AdvanceAccessAsync();
            Assert.Null(await s.AuditAsync("alice", a.Id));
            Assert.Null(await s.LookupAsync("alice", a.Id));
            Assert.Equal("denied", await s.ReconcileAsync("alice", a.Id));
            Assert.Equal("denied", await s.ReserveAsync(a));
        }
        Assert.Equal(1, s.Inspection.OwnerCalls);
    }

    /// <summary>Revocation between reservation and dispatch releases an unissued attempt.</summary>
    /// <returns>Completes after confirming another authorized actor can act.</returns>
    [Fact]
    public async Task RevocationBeforeDispatchCannotStrandTask()
    {
        var p = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p));
        await s.DeliverAsync(s.Answer!);
        var a = Attempt(s);
        await s.ReserveAsync(a);
        await s.AdvanceAccessAsync();
        Assert.Equal("denied", await s.CommitAsync(a));
        Assert.Equal(0, s.Inspection.OwnerCalls);
        Assert.Equal("reserved", await s.ReserveAsync(Attempt(s, "bob")));
    }

    /// <summary>Simultaneous callers through one gate produce one reservation.</summary>
    /// <returns>Completes after attempting both winners against a single scripted owner.</returns>
    [Fact]
    public async Task ConcurrentSubmissionsSerializeAtOneActivation()
    {
        var p = Plan();
        await using var s = await WorkflowCoreTaskSimulator.OpenAsync(p, Scenario(p));
        await s.DeliverAsync(s.Answer!);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Submit(DecisionAttempt command)
        {
            await start.Task;
            return await s.ReserveAsync(command);
        }
        var a = Attempt(s);
        var b = Attempt(s, "bob");
        var contenders = Task.WhenAll(Submit(a), Submit(b));
        start.SetResult();
        var results = await contenders;
        Assert.Single(results, x => x == "reserved");
        Assert.Single(results, x => x == "conflict");
        var winner = results[0] == "reserved" ? a : b;
        var deliveries = await Task.WhenAll(s.CommitAsync(winner), s.CommitAsync(winner));
        Assert.All(deliveries, x => Assert.Equal("applied", x));
        Assert.Equal(1, s.Inspection.Effects);
    }
}
