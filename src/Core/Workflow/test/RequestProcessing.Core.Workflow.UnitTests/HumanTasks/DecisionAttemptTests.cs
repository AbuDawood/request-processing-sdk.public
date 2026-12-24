using RequestProcessing.Core.Workflow.HumanTasks;
using Xunit;

namespace RequestProcessing.Core.Workflow.UnitTests.HumanTasks;

/// <summary>Protects the one-reservation rule at the activation boundary.</summary>
public sealed class DecisionAttemptTests
{
    /// <summary>Retains the original reservation across uncertainty and mismatched receipts.</summary>
    [Fact]
    public void UncertaintyDoesNotAuthorizeAnotherWriter()
    {
        var run = Guid.NewGuid();
        var task = new TaskActivation(run, "review", 1);
        var intent = new ResolutionIntent(run, 1, 1, 0, new("route", 1, new string('a', 64)), "input", "operation");
        task.Begin(intent);
        var command = new DecisionAttempt("D-17", "alice", "accept", run, 2, 1, 3, 9, "detail");
        Assert.Equal("conflict", task.Reserve(command, "digest", 2, 9, true));
        task.Confirm(new(intent, "found", new("assignment", 3, "User", "alice", DateTimeOffset.UnixEpoch, "assigned")), "User");
        Assert.Equal("denied", task.Reserve(command, "digest", 2, 9, false));
        Assert.Equal("reserved", task.Reserve(command, "digest", 2, 9, true));
        var held = task.Reservation! with
        {
            Status = "uncertain"
        };
        task.Settle(held);
        Assert.Equal("uncertain", task.Reserve(command, "digest", 2, 9, true));
        Assert.Equal("denied", task.Reserve(command, "digest", 2, 10, false));
        Assert.Same(held, task.Reservation);
        Assert.Equal("conflict", task.Reserve(command, "changed", 2, 9, true));
        Assert.Equal("conflict", task.Reserve(command with
        {
            Id = "B"
        }, "digest", 2, 9, true));
        Assert.Throws<InvalidOperationException>(() => task.Settle(held with { Digest = "changed", Status = "refused" }));
        Assert.Throws<InvalidOperationException>(() => task.Suspend(4));
        Assert.Throws<InvalidOperationException>(task.Close);
        task.Settle(held with
        {
            Status = "applied",
            Outcome = "accepted"
        });
        Assert.Equal("applied", task.Reserve(command, "digest", 2, 10, true));
        Assert.True(task.Closed);
        Assert.Null(task.Current);
        Assert.Null(task.Reservation);
    }
}
