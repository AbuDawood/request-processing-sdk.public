using RequestProcessing.Core.Workflow.HumanTasks;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.HumanTasks;

/// <summary>Checks activation authority without an adapter.</summary>
public sealed class TaskActivationTests
{
    /// <summary>Rejects wrong identity, missing evidence and changed targets at the same revision.</summary>
    [Fact]
    public void ResolverEvidenceMustMatch()
    {
        var run = Guid.NewGuid();
        var task = new TaskActivation(run, "review", 1);
        var intent = new ResolutionIntent(run, 1, 1, 0, new("route", 1, new string('a', 64)), "input", "operation");
        task.Begin(intent);
        var reply = new AssignmentReply(intent, "found", new("A1", 1, "User", "alice", DateTimeOffset.UnixEpoch, "initial"));
        Assert.Equal("stale", task.Check(reply with
        {
            Intent = intent with
            {
                Run = Guid.NewGuid()
            }
        }, "User"));
        Assert.Equal("stale", task.Check(reply, "CandidatePool"));
        Assert.Null(task.Current);
        task.Confirm(reply, "User");
        task.Suspend(1);
        var newer = intent with
        {
            Visit = 3,
            MinimumRevision = 1,
            Operation = "new"
        };
        task.Begin(newer);
        Assert.Equal("stale", task.Check(reply, "User"));
        var conflict = reply with
        {
            Intent = newer,
            Assignment = reply.Assignment with
            {
                Target = "bob"
            }
        };
        Assert.Equal("conflict", task.Check(conflict, "User"));
        Assert.True(task.Blocked);
        Assert.Null(task.Current);
        Assert.Equal("alice", Assert.Single(task.History).Target);
        task.Close();
        Assert.Throws<InvalidOperationException>(() => task.Begin(newer));
    }
}
