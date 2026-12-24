using RequestProcessing.Core.Workflow.Controls;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.Controls;

/// <summary>Checks operational ordering independently of storage and provider liveness.</summary>
public sealed class RunControlTests
{
    private static ControlCommand Pause(long revision = 0) =>
        new(Guid.NewGuid(), Guid.NewGuid(), ControlAction.Pause, revision, "maintenance");

    /// <summary>Completion wins a pending pause. A lost acknowledgement cannot stand in for a checkpoint.</summary>
    [Fact]
    public void PendingPauseRequiresPositiveEvidence()
    {
        var request = Pause();
        var initial = new ControlGate();
        Assert.Equal((initial, "refused"), initial.Request(request, true));
        var (pending, result) = initial.Request(request, false);
        Assert.Equal("pending", result);
        Assert.Equal((pending, "pending"), pending.Confirm(false, true, 1, 0));
        Assert.Equal((pending, "conflict"), pending.Request(Pause(), false));
        Assert.Equal((new ControlGate("enabled", 2, 1), "superseded"), pending.Confirm(true, false, 1, 1));
        var (effective, disposition) = pending.Confirm(false, false, 1, 0);
        Assert.Equal("effective", disposition);
        Assert.Equal(new ControlGate("paused", 2, 1, request.CommandId), effective);
    }

    /// <summary>The authorized release captures input order and retains a later wake before lifting the exact hold.</summary>
    [Fact]
    public void ReleaseHasAFixedPositionAndCannotClearALaterHold()
    {
        var command = Pause();
        var first = new ControlGate().Request(command, false).Gate.Confirm(false, false, 0, 0).Gate;
        var resume = new ControlCommand(command.RunId, Guid.NewGuid(), ControlAction.Resume,
            first.Revision, "restored", first.HoldId, first.Generation);
        Assert.Equal((first, "conflict"), first.Request(resume with
        {
            HoldId = Guid.NewGuid()
        }, false));
        var pending = first.Request(resume, false).Gate;
        var draining = pending.Confirm(false, false, 2, 0).Gate;
        Assert.Equal(new ControlGate("draining", 4, 1, first.HoldId, 2), draining);
        Assert.Equal((draining, "pending"), draining.Confirm(false, false, 3, 1));
        Assert.Throws<InvalidOperationException>(() => draining.Confirm(false, false, 1, 1));
        var enabled = draining.Confirm(false, false, 3, 2).Gate;
        Assert.Equal(new ControlGate("enabled", 5, 1), enabled);
        var next = enabled.Request(Pause(enabled.Revision), false).Gate.Confirm(false, false, 3, 2).Gate;
        Assert.Equal(2, next.Generation);
        Assert.Equal((next, "conflict"), next.Request(resume with
        {
            ExpectedRevision = next.Revision
        }, false));
        Assert.Equal((next, "conflict"), next.Request(resume with
        {
            ExpectedRevision = next.Revision,
            HoldId = next.HoldId
        }, false));
    }

    /// <summary>Commands only carry bounded codes, action-specific preconditions and one identity.</summary>
    [Fact]
    public void OperationAndHumanControlShapesAreDisjoint()
    {
        var command = Pause();
        Assert.True(command.Valid);
        Assert.False((command with
        {
            Reason = "free text"
        }).Valid);
        Assert.False((command with
        {
            Reason = new string('a', 65)
        }).Valid);
        Assert.False((command with
        {
            Generation = 1
        }).Valid);
        Assert.False((command with
        {
            HoldId = Guid.NewGuid()
        }).Valid);
        Assert.False((command with
        {
            Action = ControlAction.Audit
        }).Valid);
        Assert.False((command with
        {
            Action = ControlAction.Resume
        }).Valid);
        var recovery = command with
        {
            Action = ControlAction.Reconcile,
            Operation = "read-01",
            Sequence = 1
        };
        Assert.True(recovery.Valid);
        Assert.True((recovery with
        {
            Action = ControlAction.RetryOperation
        }).Valid);
        Assert.False((recovery with
        {
            Sequence = 0
        }).Valid);
        Assert.False((recovery with
        {
            Operation = null
        }).Valid);
        Assert.False((recovery with
        {
            Action = ControlAction.Pause
        }).Valid);
    }
}
