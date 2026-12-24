using System.Text.Json;
using RequestProcessing.Core.Workflow.Simulation;
using RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;
using Xunit;
using static RequestProcessing.Core.Workflow.IntegrationTests.PresenceSimulation.PresenceScenario;

namespace RequestProcessing.Core.Workflow.IntegrationTests.PresenceSimulation;

/// <summary>Exercises the scripted authority and native session boundaries for presence confirmation.</summary>
public sealed class PresenceAccessTests
{
    /// <summary>Releases two eligible reviewers together and verifies only one can reach the owner.</summary>
    /// <returns>Completes after both reviewers attempt to submit their distinct commands.</returns>
    [Fact]
    public async Task ConcurrentAttemptsCanCommitOnlyTheReservedDecision()
    {
        var profile = PresenceProfile.Load();
        await using var run = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, Create(profile, ManagerStatus.Absent));
        Assert.Equal("applied", await run.DeliverAsync(run.Answer!));
        var commands = new[] { Attempt(run), Attempt(run, "admin-b", "approve", id: "D-18") };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reservations = commands.Select(async command =>
        {
            await start.Task;
            return await run.ReserveAsync(command);
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(reservations);
        Assert.Equal(new[] { "conflict", "reserved" }, results.Order(StringComparer.Ordinal));
        for (int i = 0; i < commands.Length; i++)
        {
            Assert.Equal(results[i] == "reserved" ? "applied" : "denied", await run.CommitAsync(commands[i]));
        }
        Assert.Equal(results[0] == "reserved" ? "rejected" : "approved", run.Inspection.Trace[^1].State);
        Assert.Equal((1, 1, 2), (run.Inspection.OwnerCalls, run.Inspection.Effects, run.Inspection.Applications));
    }

    /// <summary>Requires scoped permission and rechecks a reservation after the directory changes.</summary>
    /// <returns>Completes after revocation and total loss of access.</returns>
    [Fact]
    public async Task ChangedAccessCannotTransferOrCompleteTheAssignment()
    {
        var profile = PresenceProfile.Load();
        var scenario = Create(profile, ManagerStatus.Absent);
        await using var run = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        Assert.Equal("applied", await run.DeliverAsync(run.Answer!));
        foreach (var actor in new[] { "visitor", "outsider", "employee-17", "requester-17", "manager-17" })
        {
            Assert.Empty(await run.ViewAsync(actor));
            Assert.Equal("denied", await run.ReserveAsync(Attempt(run, actor)));
        }
        var decision = Attempt(run);
        Assert.Equal("conflict", await run.ReserveAsync(decision with
        {
            Assignment = 2
        }));
        Assert.Equal("conflict", await run.ReserveAsync(decision with
        {
            Owner = 8
        }));
        Assert.Equal("reserved", await run.ReserveAsync(decision));
        await run.AdvanceAccessAsync();
        Assert.Equal("denied", await run.CommitAsync(decision));
        Assert.Null(await run.AuditAsync("admin-a", decision.Id));
        Assert.Empty(await run.ViewAsync("manager-17"));
        Assert.Empty(await run.ViewAsync("admin-a"));
        Assert.Equal("denied", await run.ReserveAsync(Attempt(run, id: "retry")));
        Assert.Contains("reject", await run.ViewAsync("admin-b"));
        Assert.Equal("fallback", run.Inspection.Trace[^1].State);
        Assert.Equal(1, run.Inspection.ResolverCalls);
        await run.AdvanceAccessAsync();
        Assert.Equal("no-eligible-actor", run.Inspection.Issue);
        Assert.Empty(await run.ViewAsync("admin-b"));
        Assert.Equal((0, 0), (run.Inspection.OwnerCalls, run.Inspection.Effects));
    }

    /// <summary>Rejects malformed reasons before reservation and accepts 300 four-byte scalars.</summary>
    /// <returns>Completes after the authorized owner response.</returns>
    [Fact]
    public async Task RejectionLimitCountsScalarsAndRequiresText()
    {
        var profile = PresenceProfile.Load();
        await using var run = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, Create(profile, ManagerStatus.Absent));
        Assert.Equal("applied", await run.DeliverAsync(run.Answer!));
        var boundary = string.Concat(Enumerable.Repeat("\U0001F4CB", profile.RejectReasonMax));
        foreach (var invalid in new[] { "", " \t", "\uD800", new string('x', 301), boundary + "x" })
        {
            Assert.Throws<ArgumentException>("reason", () => Attempt(run, reason: invalid));
        }
        Assert.Equal(0, run.Inspection.OwnerCalls);
        var valid = Attempt(run, reason: boundary);
        Assert.Equal("reserved", await run.ReserveAsync(valid));
        Assert.Equal("applied", await run.CommitAsync(valid));
        Assert.Equal(1, run.Inspection.Effects);
    }

    /// <summary>Rejects unsupported facts and direct return even with the correct target and owner.</summary>
    /// <returns>Completes without another checkpoint or owner effect.</returns>
    [Fact]
    public async Task ExternalSignalsCannotBypassManagerApproval()
    {
        var profile = PresenceProfile.Load();
        var scenario = Create(profile, ManagerStatus.Present);
        await using var run = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
        Assert.Equal("applied", await run.DeliverAsync(run.Answer!));
        Assert.Empty(await run.ViewAsync("admin-a"));
        Assert.Equal("denied", await run.ReserveAsync(Attempt(run)));
        var before = run.Inspection;
        Assert.Empty(profile.Plan.Policy.Inbound);
        for (int i = 0; i < scenario.Facts.Length; i++)
        {
            Assert.Equal("denied", await run.FactAsync(i));
        }
        Assert.Equal("denied", await run.ReserveAsync(Attempt(run, "manager-17", "return")));
        Assert.Equal(before, run.Inspection);
        Assert.Equal(new[] { "approve", "reject" }, (await run.ViewAsync("manager-17")).ToArray());
    }

    /// <summary>Proves equal scripts and command keys cannot cross host or diagnostic boundaries.</summary>
    /// <returns>Completes once both native hosts have released their resources.</returns>
    [Fact]
    public async Task ParallelAssignmentsKeepEffectsAndSensitiveDataPrivate()
    {
        var profile = PresenceProfile.Load();
        async Task<TaskInspection> RunAsync(bool reject)
        {
            var scenario = Create(profile, reject ? ManagerStatus.Absent : ManagerStatus.Present);
            var run = await WorkflowCoreTaskSimulator.OpenAsync(profile.Plan, scenario);
            await using (run)
            {
                Assert.Equal("applied", await run.DeliverAsync(run.Answer!));
                var snapshot = run.Inspection;
                var command = reject ? Attempt(run, reason: "private-rejection-text") : Attempt(run, "manager-17", "approve");
                Assert.Equal("reserved", await run.ReserveAsync(command));
                Assert.Equal("applied", await run.CommitAsync(command));
                Assert.Equal((0, 1), (snapshot.Effects, snapshot.Applications));
                Assert.Equal((1, 2), (run.Inspection.Effects, run.Inspection.Applications));
                Assert.Null(await run.AuditAsync("visitor", command.Id));
                var diagnostics = JsonSerializer.Serialize(run.Inspection);
                var actors = scenario.Access.SelectMany(snapshot => snapshot).Select(grant => grant.Actor).Distinct();
                foreach (var value in actors.Append(scenario.Subject).Append("private-rejection-text"))
                {
                    Assert.DoesNotContain(value, diagnostics);
                }
            }
            Assert.True(run.Inspection.Disposed);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => run.ViewAsync("admin-a"));
            return run.Inspection;
        }
        var results = await Task.WhenAll(RunAsync(true), RunAsync(false));
        Assert.Equal("rejected", results[0].Trace[^1].State);
        Assert.Equal("approved", results[1].Trace[^1].State);
    }
}
